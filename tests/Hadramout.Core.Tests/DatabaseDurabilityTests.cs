using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Hadramout.Core;
using Hadramout.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed partial class DatabaseDurabilityTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BackupSmokeCheckpointsCoverEveryRequiredPhase(bool encrypted)
    {
        var observed = new List<string>();
        Assert.True(encrypted ? EncryptedBackupProbe.Verify(observed.Add) : BackupProbe.Verify(observed.Add));
        string[] expected = encrypted
            ? ["workspace-ready", "source-open", "source-seeded", "source-closed", "encrypted-created",
                "precaution-prepared", "candidate-open", "candidate-checked", "workspace-cleaned"]
            : ["workspace-ready", "source-open", "source-seeded", "snapshot-created", "restore-prepared",
                "source-closed", "candidate-open", "candidate-checked", "workspace-cleaned"];
        Assert.Equal(expected, observed.ToArray());
    }

    [Fact]
    public void NewDatabaseHasIdentityVersionAndDurabilitySettings()
    {
        using var file = new TestFile();
        using var c = DatabaseStore.Open(file.Path);
        Assert.Equal((long)DatabaseStore.ApplicationId, Scalar(c, "PRAGMA application_id"));
        Assert.Equal((long)DatabaseStore.CurrentSchemaVersion, Scalar(c, "PRAGMA user_version"));
        Assert.Equal(1L, Scalar(c, "PRAGMA foreign_keys"));
        Assert.Equal(2L, Scalar(c, "PRAGMA synchronous"));
        Assert.Equal("wal", Scalar(c, "PRAGMA journal_mode"));
        Assert.Equal("ok", Scalar(c, "PRAGMA quick_check"));
    }

    [Fact]
    public void VersionOneUpgradePreservesRowsAndAddsIndexes()
    {
        using var file = new TestFile();
        Guid id;
        using (var c = DatabaseStore.Open(file.Path))
        {
            using var db = Context(c);
            var site = new Site { Name = "retained" };
            id = site.Id;
            db.Sites.Add(site);
            db.SaveChanges();
            RecreateLegacyFixture(c, 1);
        }
        using var upgraded = DatabaseStore.Open(file.Path);
        using var read = Context(upgraded);
        Assert.Equal(id, read.Sites.Single().Id);
        Assert.Equal((long)DatabaseStore.CurrentSchemaVersion, Scalar(upgraded, "PRAGMA user_version"));
        Assert.Equal(2L, Scalar(upgraded, """
            SELECT count(*) FROM sqlite_schema WHERE type='index'
            AND name IN ('IX_voucher_batches_BackendId_PlanId','IX_voucher_reservations_BackendId_BatchId')
            """));
    }

    [Fact]
    public void FailedMigrationRollsBackSchemaAndVersion()
    {
        using var file = new TestFile();
        using (var c = DatabaseStore.Open(file.Path))
        {
            RecreateLegacyFixture(c, 1);
            // Force failure at the second DDL statement without changing the original migration.
            Execute(c, "CREATE INDEX IX_voucher_reservations_BackendId_BatchId ON sites(Name);");
        }
        Assert.Throws<SqliteException>(() => DatabaseStore.Open(file.Path));
        using var raw = file.OpenRaw();
        Assert.Equal(1L, Scalar(raw, "PRAGMA user_version"));
        Assert.Equal(0L, Scalar(raw, "SELECT count(*) FROM sqlite_schema WHERE name='IX_voucher_batches_BackendId_PlanId'"));
        Assert.Equal("ok", Scalar(raw, "PRAGMA quick_check"));
    }

    [Fact]
    public void ForeignUnversionedDatabaseIsRejectedWithoutRemovingData()
    {
        using var file = new TestFile();
        using (var raw = file.OpenRaw())
            Execute(raw, "CREATE TABLE foreign_data (value TEXT); INSERT INTO foreign_data VALUES ('keep');");
        Assert.Throws<InvalidOperationException>(() => DatabaseStore.Open(file.Path));
        using var reopened = file.OpenRaw();
        Assert.Equal("keep", Scalar(reopened, "SELECT value FROM foreign_data"));
        Assert.Equal(0L, Scalar(reopened, "PRAGMA user_version"));
    }

    [Fact]
    public void FutureSchemaIsRejectedWithoutDowngrade()
    {
        using var file = new TestFile();
        using (var c = DatabaseStore.Open(file.Path))
            Execute(c, "PRAGMA user_version=999;");
        Assert.Throws<InvalidOperationException>(() => DatabaseStore.Open(file.Path));
        using var raw = file.OpenRaw();
        Assert.Equal(999L, Scalar(raw, "PRAGMA user_version"));
    }

    [Fact]
    public void WrongApplicationIdentityIsRejected()
    {
        using var file = new TestFile();
        using (var c = DatabaseStore.Open(file.Path))
            Execute(c, "PRAGMA application_id=123;");
        Assert.Throws<InvalidOperationException>(() => DatabaseStore.Open(file.Path));
        using var raw = file.OpenRaw();
        Assert.Equal(123L, Scalar(raw, "PRAGMA application_id"));
    }

    [Fact]
    public void DisposedUncommittedTransactionDoesNotAffectCommittedRows()
    {
        using var file = new TestFile();
        using (var c = DatabaseStore.Open(file.Path))
        using (var db = Context(c))
        {
            db.Sites.Add(new Site { Name = "committed" });
            db.SaveChanges();
            using var tx = db.Database.BeginTransaction();
            db.Sites.Add(new Site { Name = "uncommitted" });
            db.SaveChanges();
            // Dispose without commit simulates rollback on connection shutdown, not power loss.
        }
        using var reopened = DatabaseStore.Open(file.Path);
        using var read = Context(reopened);
        Assert.Equal("committed", read.Sites.Single().Name);
    }

    [Fact]
    public void ConcurrentInitializersAgreeOnVersion()
    {
        using var file = new TestFile();
        Parallel.For(0, 4, _ =>
        {
            using var c = DatabaseStore.Open(file.Path);
            Assert.Equal((long)DatabaseStore.CurrentSchemaVersion, Scalar(c, "PRAGMA user_version"));
        });
        using var final = DatabaseStore.Open(file.Path);
        Assert.Equal("ok", Scalar(final, "PRAGMA quick_check"));
    }

    [Fact]
    public void MigrationSchemaEnforcesCrossBackendAndDuplicateConstraints()
    {
        using var file = new TestFile();
        using var c = DatabaseStore.Open(file.Path);
        using var db = Context(c);
        var site = new Site { Name = "site" };
        var router = new Router { SiteId = site.Id, Name = "router" };
        var first = new Backend { RouterId = router.Id, Kind = BackendKind.Hotspot };
        var second = new Backend { RouterId = router.Id, Kind = BackendKind.UserManager6 };
        var plan = new Plan { BackendId = first.Id, Name = "plan" };
        var batch = new VoucherBatch { BackendId = first.Id, PlanId = plan.Id };
        db.AddRange(site, router, first, second, plan, batch);
        db.SaveChanges();
        db.Reservations.Add(new VoucherReservation { BackendId = first.Id, BatchId = batch.Id, Username = "001" });
        db.SaveChanges();
        db.Reservations.Add(new VoucherReservation { BackendId = first.Id, BatchId = batch.Id, Username = "001" });
        Assert.Throws<DbUpdateException>(() => db.SaveChanges());
        db.ChangeTracker.Clear();
        db.Reservations.Add(new VoucherReservation { BackendId = second.Id, BatchId = batch.Id, Username = "002" });
        Assert.Throws<DbUpdateException>(() => db.SaveChanges());
    }

    [Fact]
    public void JournalPersistsOneShotClaimAcrossReopenAndNeverRearms()
    {
        using var file = new TestFile();
        Guid id = SeedReservation(file.Path, BackendKind.UserManager6);
        var journal = new UserManager6CreateJournal(file.Path);
        var entry = journal.Prepare(id, "admin");
        Assert.Equal("001", entry.Username);
        Assert.Equal(UserManager6CreateState.Prepared, entry.State);
        Assert.False(journal.TryMarkAcknowledged(id));
        Assert.True(journal.TryBeginDispatch(id));
        var reopened = new UserManager6CreateJournal(file.Path);
        Assert.Equal(UserManager6CreateState.DispatchStarted, reopened.Read(id)!.State);
        Assert.False(reopened.TryBeginDispatch(id));
        Assert.True(reopened.TryMarkIndeterminate(id));
        Assert.False(reopened.TryBeginDispatch(id));
        Assert.False(reopened.TryMarkAcknowledged(id));
        Assert.Equal(UserManager6CreateState.Indeterminate, reopened.Read(id)!.State);
    }

    [Fact]
    public void JournalAcknowledgementIsTerminalAndCannotBeReplayed()
    {
        using var file = new TestFile();
        Guid id = SeedReservation(file.Path, BackendKind.UserManager6);
        var journal = new UserManager6CreateJournal(file.Path);
        journal.Prepare(id, "admin");
        Assert.True(journal.TryBeginDispatch(id));
        Assert.True(journal.TryMarkAcknowledged(id));
        Assert.False(journal.TryBeginDispatch(id));
        Assert.False(journal.TryMarkIndeterminate(id));
        Assert.Equal(UserManager6CreateState.Acknowledged, journal.Read(id)!.State);
        Assert.Throws<SqliteException>(() => journal.Prepare(id, "admin"));
    }

    [Fact]
    public void ConcurrentDispatchClaimsHaveExactlyOneWinner()
    {
        using var file = new TestFile();
        Guid id = SeedReservation(file.Path, BackendKind.UserManager6);
        var journal = new UserManager6CreateJournal(file.Path);
        journal.Prepare(id, "admin");
        int winners = 0;
        Parallel.For(0, 8, _ =>
        {
            if (new UserManager6CreateJournal(file.Path).TryBeginDispatch(id))
                Interlocked.Increment(ref winners);
        });
        Assert.Equal(1, winners);
        Assert.Equal(UserManager6CreateState.DispatchStarted, journal.Read(id)!.State);
    }

    [Theory]
    [InlineData(BackendKind.Hotspot)]
    [InlineData(BackendKind.UserManager7)]
    [InlineData(BackendKind.Pppoe)]
    public void JournalRejectsOtherBackendReservations(BackendKind kind)
    {
        using var file = new TestFile();
        Guid id = SeedReservation(file.Path, kind);
        var journal = new UserManager6CreateJournal(file.Path);
        Assert.Throws<InvalidOperationException>(() => journal.Prepare(id, "admin"));
        Assert.Null(journal.Read(id));
        Assert.False(journal.TryBeginDispatch(id));
    }

    [Fact]
    public void JournalRejectsRewrittenIdentityAndDirectRearmOrDeletion()
    {
        using var file = new TestFile();
        Guid id = SeedReservation(file.Path, BackendKind.UserManager6);
        var journal = new UserManager6CreateJournal(file.Path);
        journal.Prepare(id, "admin");
        using var c = DatabaseStore.Open(file.Path);
        Execute(c, "UPDATE voucher_reservations SET Username='002';");
        Assert.False(journal.TryBeginDispatch(id));
        Execute(c, "UPDATE voucher_reservations SET Username='001';");
        Assert.True(journal.TryBeginDispatch(id));
        Assert.Throws<SqliteException>(() => Execute(c, "UPDATE um6_create_journal SET State=1;"));
        Assert.Throws<SqliteException>(() => Execute(c, "UPDATE um6_create_journal SET Customer='other', State=3;"));
        Assert.Throws<SqliteException>(() => Execute(c, "DELETE FROM um6_create_journal;"));
        Assert.Throws<SqliteException>(() => Execute(c, """
            INSERT OR REPLACE INTO um6_create_journal SELECT ReservationId,BackendId,RouterId,Customer,Username,1
            FROM um6_create_journal;
            """));
        Assert.Equal(UserManager6CreateState.DispatchStarted, journal.Read(id)!.State);
    }

    [Fact]
    public void JournalRestoreGuardNeverAllowsLossOfPreparedOrClaimedEvidence()
    {
        using var file = new TestFile();
        using var candidate = new TestFile();
        Guid id = SeedReservation(file.Path, BackendKind.UserManager6);
        using (var c = DatabaseStore.Open(candidate.Path)) { }
        UserManager6CreateJournal.RequireEquivalentForRestore(file.Path, candidate.Path);
        var journal = new UserManager6CreateJournal(file.Path);
        journal.Prepare(id, "admin");
        Assert.Throws<InvalidOperationException>(() =>
            UserManager6CreateJournal.RequireEquivalentForRestore(file.Path, candidate.Path));
        Assert.Throws<InvalidOperationException>(() =>
            UserManager6CreateJournal.RequireEquivalentForRestore(candidate.Path, file.Path));
        Assert.True(journal.TryBeginDispatch(id));
        Assert.Throws<InvalidOperationException>(() =>
            UserManager6CreateJournal.RequireEquivalentForRestore(file.Path, candidate.Path));
    }

    [Theory]
    [InlineData("prepared")]
    [InlineData("started")]
    [InlineData("indeterminate")]
    [InlineData("acknowledged")]
    public void JournalRestoreAcceptsExactHistoryWithoutRearming(string state)
    {
        using var file = new TestFile();
        using var candidate = new TestFile();
        Guid id = SeedReservation(file.Path, BackendKind.UserManager6);
        var journal = new UserManager6CreateJournal(file.Path);
        journal.Prepare(id, "admin");
        if (state != "prepared") Assert.True(journal.TryBeginDispatch(id));
        if (state == "indeterminate") Assert.True(journal.TryMarkIndeterminate(id));
        if (state == "acknowledged") Assert.True(journal.TryMarkAcknowledged(id));
        DatabaseBackup.Create(file.Path, candidate.Path);
        UserManager6CreateJournal.RequireEquivalentForRestore(file.Path, candidate.Path);
        var restored = new UserManager6CreateJournal(candidate.Path);
        Assert.Equal(journal.Read(id), restored.Read(id));
        if (state != "prepared") Assert.False(restored.TryBeginDispatch(id));
    }

    [Theory]
    [InlineData("stale-state")]
    [InlineData("newer-state")]
    [InlineData("username")]
    [InlineData("plan")]
    [InlineData("router")]
    [InlineData("site")]
    public void JournalRestoreRejectsChangedStateOrTarget(string condition)
    {
        using var file = new TestFile();
        using var candidate = new TestFile();
        Guid id = SeedReservation(file.Path, BackendKind.UserManager6);
        var journal = new UserManager6CreateJournal(file.Path);
        journal.Prepare(id, "admin");
        DatabaseBackup.Create(file.Path, candidate.Path);
        var restored = new UserManager6CreateJournal(candidate.Path);
        if (condition == "stale-state") Assert.True(journal.TryBeginDispatch(id));
        else if (condition == "newer-state") Assert.True(restored.TryBeginDispatch(id));
        else
        {
            using var c = DatabaseStore.OpenExisting(candidate.Path);
            Execute(c, condition switch
            {
                "username" => "UPDATE voucher_reservations SET Username='002';",
                "plan" => "UPDATE plans SET Name='different';",
                "router" => "UPDATE routers SET Name='different';",
                "site" => "UPDATE sites SET Name='different';",
                _ => throw new InvalidOperationException()
            });
        }
        Assert.Throws<InvalidOperationException>(() =>
            UserManager6CreateJournal.RequireEquivalentForRestore(file.Path, candidate.Path));
    }

    [Fact]
    public void VersionFourMigrationPreservesReservationAndCreatesEmptyJournal()
    {
        using var file = new TestFile();
        Guid id = SeedReservation(file.Path, BackendKind.UserManager6);
        using (var c = DatabaseStore.Open(file.Path))
            RecreateLegacyFixture(c, 4);
        using var upgraded = DatabaseStore.OpenExisting(file.Path);
        Assert.Equal((long)DatabaseStore.CurrentSchemaVersion, Scalar(upgraded, "PRAGMA user_version;"));
        Assert.Equal(1L, Scalar(upgraded, "SELECT count(*) FROM voucher_reservations;"));
        Assert.Equal(0L, Scalar(upgraded, "SELECT count(*) FROM um6_create_journal;"));
        Assert.Equal("001", new UserManager6CreateJournal(file.Path).Prepare(id, "admin").Username);
    }

    [Fact]
    public void OpenExistingCannotInitializeAnUnownedEmptyFile()
    {
        using var file = new TestFile();
        using (var raw = file.OpenRaw()) Execute(raw, "PRAGMA user_version=0;");
        Assert.Throws<InvalidOperationException>(() => DatabaseStore.OpenExisting(file.Path));
        using var reopened = file.OpenRaw();
        Assert.Equal(0L, Scalar(reopened, "PRAGMA application_id;"));
        Assert.Equal(0L, Scalar(reopened, "PRAGMA user_version;"));
    }

    [Fact]
    public void RecoveryReviewIsRouterScopedAndPaginatesWithoutRearming()
    {
        using var file = new TestFile();
        Guid first = SeedReservation(file.Path, BackendKind.UserManager6);
        var journal = new UserManager6CreateJournal(file.Path);
        var initial = journal.Prepare(first, "admin");
        Guid[] additional = new Guid[4];
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var db = Context(c))
        {
            var original = db.Reservations.Single();
            for (int i = 0; i < additional.Length; i++)
            {
                var reservation = new VoucherReservation
                {
                    BackendId = original.BackendId, BatchId = original.BatchId, Username = "extra-" + i
                };
                additional[i] = reservation.Id;
                db.Reservations.Add(reservation);
            }
            var router = new Router { SiteId = db.Sites.Single().Id, Name = "other-router" };
            var backend = new Backend { RouterId = router.Id, Kind = BackendKind.UserManager6 };
            var plan = new Plan { BackendId = backend.Id, Name = "day" };
            var batch = new VoucherBatch { BackendId = backend.Id, PlanId = plan.Id };
            var other = new VoucherReservation { BackendId = backend.Id, BatchId = batch.Id, Username = "001" };
            db.AddRange(router, backend, plan, batch, other);
            db.SaveChanges();
            journal.Prepare(other.Id, "admin");
            Assert.True(journal.TryBeginDispatch(other.Id));
            Assert.Equal(1L, journal.ReadCounts(router.Id).RequiresReview);
        }
        foreach (Guid id in additional) journal.Prepare(id, "admin");
        Assert.True(journal.TryBeginDispatch(first));
        Assert.True(journal.TryBeginDispatch(additional[0]));
        Assert.True(journal.TryMarkIndeterminate(additional[0]));
        Assert.True(journal.TryBeginDispatch(additional[1]));
        Assert.True(journal.TryMarkAcknowledged(additional[1]));
        Assert.True(journal.TryBeginDispatch(additional[2]));
        var counts = journal.ReadCounts(initial.RouterId);
        Assert.Equal(new UserManager6CreationCounts(1, 2, 1, 1), counts);
        Assert.Equal(4L, counts.RequiresReview);

        var page = journal.ReadReviewPage(initial.RouterId, pageSize: 2);
        Assert.Equal(2, page.Rows.Count);
        Assert.NotNull(page.NextAfterReservationId);
        var next = journal.ReadReviewPage(initial.RouterId, page.NextAfterReservationId, 2);
        Assert.Equal(2, next.Rows.Count);
        Assert.Null(next.NextAfterReservationId);
        var rows = page.Rows.Concat(next.Rows).ToArray();
        Assert.Equal(4, rows.Select(row => row.Entry.ReservationId).Distinct().Count());
        Assert.All(rows, row =>
        {
            Assert.Equal(initial.RouterId, row.Entry.RouterId);
            Assert.True(row.LocalIdentityMatches);
            Assert.False(journal.TryBeginDispatch(row.Entry.ReservationId));
        });
        Assert.DoesNotContain(rows, row => row.Entry.ReservationId == additional[3]);
        Assert.Equal(counts, journal.ReadCounts(initial.RouterId));
    }

    [Fact]
    public void RecoveryReviewReportsDriftInsteadOfHidingClaimedRow()
    {
        using var file = new TestFile();
        Guid id = SeedReservation(file.Path, BackendKind.UserManager6);
        var journal = new UserManager6CreateJournal(file.Path);
        var entry = journal.Prepare(id, "admin");
        Assert.True(journal.TryBeginDispatch(id));
        using (var c = DatabaseStore.OpenExisting(file.Path))
            Execute(c, "UPDATE voucher_reservations SET Username='changed';");
        var row = Assert.Single(journal.ReadReviewPage(entry.RouterId).Rows);
        Assert.Equal("001", row.Entry.Username);
        Assert.False(row.LocalIdentityMatches);
        Assert.Equal(UserManager6CreateState.DispatchStarted, row.Entry.State);
        Assert.False(journal.TryBeginDispatch(id));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(501)]
    public void RecoveryReviewRejectsUnboundedPages(int pageSize)
    {
        using var file = new TestFile();
        var journal = new UserManager6CreateJournal(file.Path);
        Assert.Throws<ArgumentOutOfRangeException>(() => journal.ReadReviewPage(Guid.NewGuid(), pageSize: pageSize));
    }

    [Fact]
    public void RecoveryReviewDoesNotCreateOrMigrateDatabase()
    {
        using var file = new TestFile();
        var journal = new UserManager6CreateJournal(file.Path);
        Assert.Throws<SqliteException>(() => journal.ReadCounts(Guid.NewGuid()));
        Assert.False(File.Exists(file.Path));
        using (var c = DatabaseStore.Open(file.Path)) RecreateLegacyFixture(c, 4);
        Assert.Throws<InvalidDataException>(() => journal.ReadReviewPage(Guid.NewGuid()));
        using var raw = file.OpenRaw();
        Assert.Equal(4L, Scalar(raw, "PRAGMA user_version;"));
    }

    [Fact]
    public void RecoveryReviewEmptyScopeIsNotAnErrorAndDoesNotCountPreparedAsUncertain()
    {
        using var file = new TestFile();
        Guid id = SeedReservation(file.Path, BackendKind.UserManager6);
        var journal = new UserManager6CreateJournal(file.Path);
        var entry = journal.Prepare(id, "admin");
        Assert.Empty(journal.ReadReviewPage(entry.RouterId).Rows);
        Assert.Null(journal.ReadReviewPage(entry.RouterId).NextAfterReservationId);
        Assert.Equal(new UserManager6CreationCounts(1, 0, 0, 0), journal.ReadCounts(entry.RouterId));
        Assert.Equal(new UserManager6CreationCounts(0, 0, 0, 0), journal.ReadCounts(Guid.NewGuid()));
    }

    [Fact]
    public void RouterTargetEnrollmentIsImmutableAndScoped()
    {
        using var file = new TestFile();
        SeedReservation(file.Path, BackendKind.UserManager6);
        Guid router;
        Guid other;
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var db = Context(c))
        {
            router = db.Routers.Single().Id;
            var second = new Router { SiteId = db.Sites.Single().Id, Name = "other" };
            db.Routers.Add(second);
            db.SaveChanges();
            other = second.Id;
        }
        using var ca = CreateEnrollmentCa();
        byte[] root = ca.RawData;
        var store = new RouterTargetStore(file.Path);
        Assert.Null(store.Read(router));
        string pin = new('a', 64);
        store.Enroll(router, "Router.TEST.", 8729, "ROUTER.TEST", pin, root);
        var target = store.Read(router);
        Assert.NotNull(target);
        Assert.Equal("router.test", target.Host);
        Assert.Equal("router.test", target.CertificateName);
        Assert.Equal(pin.ToUpperInvariant(), target.LeafSha256);
        Assert.Equal(root, target.TrustedRootDer);
        Assert.Throws<SqliteException>(() => store.Enroll(router, "different.test", 8729, "router.test", pin, root));
        Assert.Throws<SqliteException>(() => store.Enroll(other, "different.test", 8729, "different.test", pin, root));
        Assert.Throws<SqliteException>(() => store.Enroll(other, "router.test", 8729, "different.test", new string('b',64), root));
        Assert.Throws<SqliteException>(() => store.Enroll(Guid.NewGuid(), "new.test", 8729, "new.test", new string('c',64), root));
        using var dbConnection = DatabaseStore.OpenExisting(file.Path);
        Assert.Throws<SqliteException>(() => Execute(dbConnection, "UPDATE router_targets SET Port=8730;"));
        Assert.Throws<SqliteException>(() => Execute(dbConnection, "DELETE FROM router_targets;"));
        Assert.Throws<SqliteException>(() => Execute(dbConnection, "INSERT OR REPLACE INTO router_targets SELECT * FROM router_targets;"));
        Assert.Null(store.Read(other));
    }

    [Theory]
    [InlineData("bad-host")]
    [InlineData("bad-port")]
    [InlineData("bad-pin")]
    [InlineData("empty-root")]
    public void RouterTargetRejectsInvalidEnrollment(string condition)
    {
        using var file = new TestFile();
        SeedReservation(file.Path, BackendKind.UserManager6);
        using var c = DatabaseStore.OpenExisting(file.Path);
        using var db = Context(c);
        Guid id = db.Routers.Single().Id;
        using var ca = CreateEnrollmentCa();
        var store = new RouterTargetStore(file.Path);
        Assert.ThrowsAny<ArgumentException>(() => store.Enroll(id,
            condition == "bad-host" ? "https://router.test" : "router.test",
            condition == "bad-port" ? 0 : 8729, "router.test",
            condition == "bad-pin" ? "invalid" : new string('a', 64),
            condition == "empty-root" ? [] : ca.RawData));
        Assert.Null(store.Read(id));
    }

    [Fact]
    public void RouterTargetRestoreRequiresIdenticalTrustRecords()
    {
        using var file = new TestFile();
        using var candidate = new TestFile();
        SeedReservation(file.Path, BackendKind.UserManager6);
        Guid id;
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var db = Context(c)) id = db.Routers.Single().Id;
        DatabaseBackup.Create(file.Path, candidate.Path);
        using var ca = CreateEnrollmentCa();
        new RouterTargetStore(file.Path).Enroll(id, "router.test", 8729, "router.test", new string('a',64), ca.RawData);
        Assert.Throws<InvalidOperationException>(() => RouterTargetStore.RequireEquivalentForRestore(file.Path, candidate.Path));
        new RouterTargetStore(candidate.Path).Enroll(id, "router.test", 8729, "router.test", new string('a',64), ca.RawData);
        RouterTargetStore.RequireEquivalentForRestore(file.Path, candidate.Path);
    }

    private static System.Security.Cryptography.X509Certificates.X509Certificate2 CreateEnrollmentCa()
    {
        using var key = System.Security.Cryptography.RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=Enrollment test CA",
            key, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension(true,false,0,true));
        using var issued = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificate(issued.RawData);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void BoundCreationIntentPersistsExactProfileAndOneShotClaim()
    {
        using var file = new TestFile();
        Guid id = SeedReservation(file.Path, BackendKind.UserManager6);
        var journal = new UserManager6CreateJournal(file.Path);
        var entry = journal.Prepare(id, "admin");
        Assert.Throws<InvalidOperationException>(() => journal.PrepareBoundIntent(id, "owner", "remote-day"));
        Assert.False(journal.TryBeginBoundDispatch(id));
        EnrollIntentTarget(file.Path, entry.RouterId);
        journal.PrepareBoundIntent(id, "owner", "remote-day");
        var reopened = new UserManager6CreateJournal(file.Path);
        var intent = reopened.ReadBoundIntent(id);
        Assert.NotNull(intent);
        Assert.Equal("day", intent.PlanName);
        Assert.Equal("owner", intent.ProfileOwner);
        Assert.Equal("remote-day", intent.ProfileName);
        Assert.Equal(new string('A',64), intent.LeafSha256);
        Assert.Throws<SqliteException>(() => reopened.PrepareBoundIntent(id, "owner", "other"));
        Assert.False(reopened.TryBeginDispatch(id));
        Assert.False(reopened.TryBeginBoundDispatch(id));
        Assert.Equal(UserManager6CreateState.Prepared, reopened.Read(id)!.State);
        new UserManager6VoucherSecretStore(file.Path).Save(id, "synthetic-secret"u8);
        Assert.True(reopened.TryBeginBoundDispatch(id));
        Assert.False(reopened.TryBeginBoundDispatch(id));
        Assert.True(reopened.TryMarkIndeterminate(id));
        Assert.False(reopened.TryBeginBoundDispatch(id));
        Assert.Equal(intent, reopened.ReadBoundIntent(id));
    }

    [Theory]
    [InlineData("username")]
    [InlineData("plan")]
    [InlineData("backend")]
    [SupportedOSPlatform("windows")]
    public void BoundCreationClaimRejectsLocalDrift(string condition)
    {
        using var file = new TestFile();
        Guid id = SeedReservation(file.Path, BackendKind.UserManager6);
        var journal = new UserManager6CreateJournal(file.Path);
        var entry = journal.Prepare(id, "admin");
        EnrollIntentTarget(file.Path, entry.RouterId);
        journal.PrepareBoundIntent(id, "admin", "day");
        new UserManager6VoucherSecretStore(file.Path).Save(id, "synthetic-secret"u8);
        using (var c = DatabaseStore.OpenExisting(file.Path))
            Execute(c, condition switch
            {
                "username" => "UPDATE voucher_reservations SET Username='002';",
                "plan" => "UPDATE plans SET Name='changed';",
                "backend" => "UPDATE backends SET Kind=1;",
                _ => throw new InvalidOperationException()
            });
        Assert.False(journal.TryBeginBoundDispatch(id));
        Assert.False(journal.TryBeginDispatch(id));
        Assert.Equal(UserManager6CreateState.Prepared, journal.Read(id)!.State);
    }

    [Fact]
    public void BoundCreationIntentCannotBeReplacedOrDeleted()
    {
        using var file = new TestFile();
        Guid id = SeedReservation(file.Path, BackendKind.UserManager6);
        var journal = new UserManager6CreateJournal(file.Path);
        var entry = journal.Prepare(id, "admin");
        EnrollIntentTarget(file.Path, entry.RouterId);
        journal.PrepareBoundIntent(id, "admin", "day");
        using var c = DatabaseStore.OpenExisting(file.Path);
        Assert.Throws<SqliteException>(() => Execute(c, "UPDATE um6_create_intents SET ProfileName='other';"));
        Assert.Throws<SqliteException>(() => Execute(c, "DELETE FROM um6_create_intents;"));
        Assert.Throws<SqliteException>(() => Execute(c, "INSERT OR REPLACE INTO um6_create_intents SELECT * FROM um6_create_intents;"));
        Assert.Equal("day", journal.ReadBoundIntent(id)!.ProfileName);
    }

    [Fact]
    public void RestoreRejectsMissingOrDifferentBoundIntentEvenWhenJournalMatches()
    {
        using var file = new TestFile();
        using var candidate = new TestFile();
        Guid id = SeedReservation(file.Path, BackendKind.UserManager6);
        var journal = new UserManager6CreateJournal(file.Path);
        var entry = journal.Prepare(id, "admin");
        EnrollIntentTarget(file.Path, entry.RouterId);
        DatabaseBackup.Create(file.Path, candidate.Path);
        journal.PrepareBoundIntent(id, "admin", "day");
        UserManager6CreateJournal.RequireEquivalentForRestore(file.Path, candidate.Path);
        Assert.Throws<InvalidOperationException>(() =>
            UserManager6CreateJournal.RequireEquivalentIntentsForRestore(file.Path, candidate.Path));
        new UserManager6CreateJournal(candidate.Path).PrepareBoundIntent(id, "admin", "other");
        Assert.Throws<InvalidOperationException>(() =>
            UserManager6CreateJournal.RequireEquivalentIntentsForRestore(file.Path, candidate.Path));
        using var identical = new TestFile();
        DatabaseBackup.Create(file.Path, identical.Path);
        UserManager6CreateJournal.RequireEquivalentIntentsForRestore(file.Path, identical.Path);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SupportedOSPlatform("windows")]
    public void VoucherSecretRoundTripDistinguishesMissingAndExplicitEmpty(bool empty)
    {
        using var file = new TestFile();
        Guid id = SeedSecretIntent(file.Path);
        var store = new UserManager6VoucherSecretStore(file.Path);
        Assert.Null(store.Load(id));
        byte[] input = empty ? [] : "synthetic-voucher-password"u8.ToArray();
        store.Save(id, input);
        using var lease = store.Load(id);
        Assert.NotNull(lease);
        Assert.True(input.AsSpan().SequenceEqual(lease.Password.Span));
        var borrowed = lease.Password;
        lease.Dispose();
        Assert.All(borrowed.ToArray(), value => Assert.Equal((byte)0, value));
        Assert.Throws<ObjectDisposedException>(() => { _ = lease.Password; });
        using var c = DatabaseStore.OpenExisting(file.Path);
        byte[] envelope = (byte[])Scalar(c, "SELECT PasswordEnvelope FROM um6_voucher_secrets;");
        Assert.NotEmpty(envelope);
        if (!empty) Assert.False(envelope.AsSpan().IndexOf(input) >= 0);
        Assert.True(new UserManager6CreateJournal(file.Path).TryBeginBoundDispatch(id));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void VoucherSecretCannotBeReplacedDeletedOrSavedWithoutPreparedIntent()
    {
        using var file = new TestFile();
        Guid id = SeedSecretIntent(file.Path);
        var store = new UserManager6VoucherSecretStore(file.Path);
        Assert.Throws<SqliteException>(() => store.Save(Guid.NewGuid(), "synthetic"u8));
        Assert.Throws<ArgumentException>(() => store.Save(id, new byte[4097]));
        store.Save(id, "synthetic-original"u8);
        Assert.Throws<SqliteException>(() => store.Save(id, "synthetic-replacement"u8));
        using var c = DatabaseStore.OpenExisting(file.Path);
        Assert.Throws<SqliteException>(() => Execute(c, "UPDATE um6_voucher_secrets SET PasswordEnvelope=X'01';"));
        Assert.Throws<SqliteException>(() => Execute(c, "DELETE FROM um6_voucher_secrets;"));
        Assert.Throws<SqliteException>(() => Execute(c, "INSERT OR REPLACE INTO um6_voucher_secrets SELECT * FROM um6_voucher_secrets;"));
        Assert.True(new UserManager6CreateJournal(file.Path).TryBeginBoundDispatch(id));
        using var lease = store.Load(id);
        Assert.NotNull(lease);
        Assert.True(lease.Password.Span.SequenceEqual("synthetic-original"u8));
    }

    [Theory]
    [InlineData("corrupt")]
    [InlineData("other-reservation")]
    [InlineData("router-password-purpose")]
    [SupportedOSPlatform("windows")]
    public void InvalidVoucherSecretRollsBackClaimWithoutRearming(string condition)
    {
        using var file = new TestFile();
        Guid id = SeedSecretIntent(file.Path);
        byte[] envelope = condition switch
        {
            "other-reservation" => RouterCredentialProtector.Protect(Guid.NewGuid(), "um6-voucher-password/v1", "synthetic"u8),
            "router-password-purpose" => RouterCredentialProtector.Protect(id, "password", "synthetic"u8),
            _ => [1]
        };
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO um6_voucher_secrets VALUES($id,$envelope);";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.Add("$envelope", SqliteType.Blob).Value = envelope;
            cmd.ExecuteNonQuery();
        }
        var journal = new UserManager6CreateJournal(file.Path);
        Assert.Throws<CryptographicException>(() => journal.TryBeginBoundDispatch(id));
        Assert.Equal(UserManager6CreateState.Prepared, journal.Read(id)!.State);
        Assert.False(journal.TryBeginDispatch(id));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void VoucherSecretRestoreCannotLoseOrChangeCiphertext()
    {
        using var file = new TestFile();
        using var candidate = new TestFile();
        Guid id = SeedSecretIntent(file.Path);
        DatabaseBackup.Create(file.Path, candidate.Path);
        new UserManager6VoucherSecretStore(file.Path).Save(id, "synthetic-one"u8);
        Assert.Throws<InvalidOperationException>(() =>
            UserManager6VoucherSecretStore.RequireEquivalentForRestore(file.Path, candidate.Path));
        new UserManager6VoucherSecretStore(candidate.Path).Save(id, "synthetic-two"u8);
        Assert.Throws<InvalidOperationException>(() =>
            UserManager6VoucherSecretStore.RequireEquivalentForRestore(file.Path, candidate.Path));
        using var identical = new TestFile();
        DatabaseBackup.Create(file.Path, identical.Path);
        UserManager6VoucherSecretStore.RequireEquivalentForRestore(file.Path, identical.Path);
    }

    [Theory]
    [InlineData("ack", 3, 4, 3, 4)]
    [InlineData("trap", 3, 3, 4, 4)]
    [InlineData("eof", 3, 3, 4, 4)]
    [InlineData("missing-profile", 1, 1, 0, 2)]
    [InlineData("existing", 2, 1, 1, 3)]
    [InlineData("lost-claim", 3, 2, 2, 3)]
    [SupportedOSPlatform("windows")]
    public async Task QualifiedCreationCoordinatesPreflightClaimAndResult(string condition, int completedReads,
        int stateValue, int outcomeValue, int commands)
    {
        var expectedState = (UserManager6CreateState)stateValue;
        var expectedOutcome = (UserManager6CoordinationOutcome)outcomeValue;
        using var file = new TestFile();
        Guid id = SeedSecretIntent(file.Path);
        new UserManager6VoucherSecretStore(file.Path).Save(id, "synthetic-voucher"u8);
        var journal = new UserManager6CreateJournal(file.Path);
        using var replies = new MemoryStream();
        await WriteReplyAsync(replies, "!re", "=version=6.49.19");
        await WriteReplyAsync(replies, "!done");
        if (completedReads >= 2 || condition != "missing-profile")
            await WriteReplyAsync(replies, "!re", "=owner=admin", "=name=day");
        await WriteReplyAsync(replies, "!done");
        if (condition != "missing-profile")
        {
            if (condition == "existing") await WriteReplyAsync(replies, "!re", "=customer=other", "=username=001");
            await WriteReplyAsync(replies, "!done");
        }
        if (condition == "ack") await WriteReplyAsync(replies, "!done", "=ret=*1");
        if (condition == "trap") await WriteReplyAsync(replies, "!trap", "=message=synthetic");

        // Observe the durable state at the actual start of add-command transmission.
        // Inject a competing claim just as the username lookup is sent.
        using var stream = new QualificationExchange(replies.ToArray(), word =>
        {
            if (word == "/tool/user-manager/user/print" && condition == "lost-claim")
                Assert.True(journal.TryBeginBoundDispatch(id));
            if (word == "/tool/user-manager/user/add")
                Assert.Equal(UserManager6CreateState.DispatchStarted, journal.Read(id)!.State);
        });
        var outcome = await UserManager6CreateCoordinator.ExecuteForQualificationAsync(file.Path, id, stream);
        Assert.Equal(expectedOutcome, outcome);
        Assert.Equal(expectedState, journal.Read(id)!.State);
        using var sent = new MemoryStream(stream.ToArray());
        var recorded = new List<string[]>();
        while (sent.Position != sent.Length)
            recorded.Add((await RouterOsWireCodec.ReadSentenceAsync(sent, CancellationToken.None))
                .Select(word => Encoding.UTF8.GetString(word)).ToArray());
        Assert.Equal(commands, recorded.Count);
        Assert.Equal("/system/resource/print", recorded[0][0]);
        Assert.Equal("/tool/user-manager/profile/print", recorded[1][0]);
        if (commands >= 3) Assert.Equal("/tool/user-manager/user/print", recorded[2][0]);
        if (commands == 4)
        {
            Assert.Equal(new[] { "/tool/user-manager/user/add", "=customer=admin", "=username=001",
                "=password=synthetic-voucher", "=disabled=yes", "=comment=hmk-create:" + id.ToString("N") }, recorded[3]);
        }
        if (expectedState != UserManager6CreateState.Prepared)
        {
            long length = stream.Length;
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                UserManager6CreateCoordinator.ExecuteForQualificationAsync(file.Path, id, stream));
            Assert.Equal(length, stream.Length);
        }
    }

    [Theory]
    [InlineData("malformed")]
    [InlineData("control")]
    [SupportedOSPlatform("windows")]
    public void ClaimRejectsNonTransmittablePasswordWithoutConsumingReservation(string condition)
    {
        using var file = new TestFile();
        Guid id = SeedSecretIntent(file.Path);
        new UserManager6VoucherSecretStore(file.Path).Save(id, condition == "malformed" ? new byte[] { 255 } : new byte[] { 0 });
        var journal = new UserManager6CreateJournal(file.Path);
        Assert.Throws<ArgumentException>(() => journal.TryBeginBoundDispatch(id));
        Assert.Equal(UserManager6CreateState.Prepared, journal.Read(id)!.State);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task QualifiedCreationInterruptedBeforePreflightCompletionNeverClaims()
    {
        using var file = new TestFile();
        Guid id = SeedSecretIntent(file.Path);
        new UserManager6VoucherSecretStore(file.Path).Save(id, "synthetic"u8);
        using var stream = new QualificationExchange([], _ => { });
        await Assert.ThrowsAsync<EndOfStreamException>(() =>
            UserManager6CreateCoordinator.ExecuteForQualificationAsync(file.Path, id, stream));
        Assert.Equal(UserManager6CreateState.Prepared, new UserManager6CreateJournal(file.Path).Read(id)!.State);
    }

    [Theory]
    [InlineData("match")]
    [InlineData("no-returned-id")]
    [InlineData("absent")]
    [InlineData("wrong-id")]
    [InlineData("bad-id")]
    [InlineData("wrong-customer")]
    [InlineData("wrong-username")]
    [InlineData("wrong-marker")]
    [InlineData("enabled")]
    [InlineData("missing-disabled")]
    [InlineData("duplicate")]
    [InlineData("trap")]
    [InlineData("wrong-version")]
    public async Task QualifiedDisabledCreationReadbackRequiresExactCompletedEvidence(string condition)
    {
        Guid id = Guid.NewGuid();
        string marker = "hmk-create:" + id.ToString("N");
        using var replies = new MemoryStream();
        await WriteReplyAsync(replies, "!re", condition == "wrong-version" ? "=version=7.20.1" : "=version=6.49.19");
        await WriteReplyAsync(replies, "!done");
        var row = new List<string> { "!re",
            condition == "wrong-id" ? "=.id=*2" : condition == "bad-id" ? "=.id=*Z" : "=.id=*1",
            condition == "wrong-customer" ? "=customer=other" : "=customer=admin",
            condition == "wrong-username" ? "=username=002" : "=username=001",
            "=comment=" + (condition == "wrong-marker" ? "different" : marker) };
        if (condition != "missing-disabled")
            row.Add(condition == "enabled" ? "=disabled=no" : "=disabled=yes");
        if (condition == "trap")
            await WriteReplyAsync(replies, "!trap", "=message=synthetic");
        else if (condition != "wrong-version")
        {
            if (condition != "absent") await WriteReplyAsync(replies, row.ToArray());
            if (condition == "duplicate") await WriteReplyAsync(replies, row.ToArray());
            await WriteReplyAsync(replies, "!done");
        }
        using var stream = new QualificationExchange(replies.ToArray(), _ => { });
        var receipt = new UserManager6CreateWireReceipt(UserManager6CreateWireOutcome.Acknowledged,
            condition == "no-returned-id" ? null : "*1");
        if (condition is "match" or "no-returned-id" or "absent")
        {
            var result = await RouterOsSession.ReadUm6DisabledCreationObservationAsync(
                stream, id, "admin", "001", receipt, CancellationToken.None);
            if (condition == "absent") Assert.Null(result);
            else
            {
                Assert.NotNull(result);
                Assert.Equal("*1", result.RemoteId);
                Assert.Equal(condition == "match", result.ReturnedIdMatched);
            }
        }
        else if (condition == "wrong-version")
            await Assert.ThrowsAsync<NotSupportedException>(() => RouterOsSession.ReadUm6DisabledCreationObservationAsync(
                stream, id, "admin", "001", receipt, CancellationToken.None));
        else
            await Assert.ThrowsAsync<InvalidDataException>(() => RouterOsSession.ReadUm6DisabledCreationObservationAsync(
                stream, id, "admin", "001", receipt, CancellationToken.None));
        using var sent = new MemoryStream(stream.ToArray());
        var version = await RouterOsWireCodec.ReadSentenceAsync(sent, CancellationToken.None);
        Assert.Equal("/system/resource/print", Encoding.UTF8.GetString(version[0]));
        if (condition != "wrong-version")
        {
            var query = await RouterOsWireCodec.ReadSentenceAsync(sent, CancellationToken.None);
            Assert.Equal(new[] { "/tool/user-manager/user/print",
                "=.proplist=.id,customer,username,disabled,comment", "?username=001" },
                query.Select(word => Encoding.UTF8.GetString(word)).ToArray());
        }
        Assert.Equal(sent.Length, sent.Position);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "*Z")]
    public async Task QualifiedDisabledCreationReadbackRejectsInvalidReceiptBeforeAnyCommand(bool acknowledged, string? remoteId)
    {
        using var stream = new QualificationExchange([], _ => { });
        var receipt = new UserManager6CreateWireReceipt(acknowledged
            ? UserManager6CreateWireOutcome.Acknowledged : UserManager6CreateWireOutcome.Indeterminate, remoteId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => RouterOsSession.ReadUm6DisabledCreationObservationAsync(
            stream, Guid.NewGuid(), "admin", "001", receipt, CancellationToken.None));
        Assert.Equal(0L, stream.Length);
    }

    [Fact]
    public async Task QualifiedDisabledCreationReadbackDoesNotAcceptIncompleteReply()
    {
        Guid id = Guid.NewGuid();
        using var replies = new MemoryStream();
        await WriteReplyAsync(replies, "!re", "=version=6.49.19");
        await WriteReplyAsync(replies, "!done");
        await WriteReplyAsync(replies, "!re", "=.id=*1", "=customer=admin", "=username=001",
            "=disabled=yes", "=comment=hmk-create:" + id.ToString("N"));
        using var stream = new QualificationExchange(replies.ToArray(), _ => { });
        await Assert.ThrowsAsync<EndOfStreamException>(() => RouterOsSession.ReadUm6DisabledCreationObservationAsync(
            stream, id, "admin", "001", new(UserManager6CreateWireOutcome.Acknowledged, "*1"), CancellationToken.None));
    }

    private static ValueTask WriteReplyAsync(Stream stream, params string[] words) =>
        RouterOsWireCodec.WriteSentenceAsync(stream,
            words.Select(word => (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(word)).ToArray(), CancellationToken.None);

    private sealed class QualificationExchange(byte[] replies, Action<string> onWord) : MemoryStream
    {
        private readonly MemoryStream input = new(replies);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            input.ReadAsync(buffer, cancellationToken);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Span.StartsWith("/"u8)) onWord(Encoding.UTF8.GetString(buffer.Span));
            return base.WriteAsync(buffer, cancellationToken);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) input.Dispose();
            base.Dispose(disposing);
        }
    }

    [Theory]
    [InlineData("match")]
    [InlineData("bare")]
    [InlineData("absent")]
    [InlineData("mismatch")]
    [InlineData("uncertain")]
    [SupportedOSPlatform("windows")]
    public async Task QualifiedCreationPersistsAcknowledgementBeforeOptionalReadback(string condition)
    {
        using var file = new TestFile();
        Guid id = SeedSecretIntent(file.Path);
        new UserManager6VoucherSecretStore(file.Path).Save(id, "synthetic"u8);
        var journal = new UserManager6CreateJournal(file.Path);
        using var replies = new MemoryStream();
        await WriteReplyAsync(replies, "!re", "=version=6.49.19");
        await WriteReplyAsync(replies, "!done");
        await WriteReplyAsync(replies, "!re", "=owner=admin", "=name=day");
        await WriteReplyAsync(replies, "!done");
        await WriteReplyAsync(replies, "!done");
        if (condition == "uncertain") await WriteReplyAsync(replies, "!trap", "=message=synthetic");
        else
        {
            if (condition == "bare") await WriteReplyAsync(replies, "!done");
            else await WriteReplyAsync(replies, "!done", "=ret=*1");
            await WriteReplyAsync(replies, "!re", "=version=6.49.19");
            await WriteReplyAsync(replies, "!done");
            if (condition != "absent")
                await WriteReplyAsync(replies, "!re", condition == "mismatch" ? "=.id=*2" : "=.id=*1",
                    "=customer=admin", "=username=001", "=disabled=yes", "=comment=hmk-create:" + id.ToString("N"));
            await WriteReplyAsync(replies, "!done");
        }
        int versionReads = 0, adds = 0;
        using var stream = new QualificationExchange(replies.ToArray(), word =>
        {
            if (word == "/tool/user-manager/user/add") adds++;
            if (word == "/system/resource/print" && ++versionReads == 2)
            {
                Assert.Equal(UserManager6CreateState.Acknowledged, journal.Read(id)!.State);
                Assert.NotNull(journal.ReadCreationEvidence(id));
                Assert.Null(journal.ReadCreationEvidence(id)!.ObservedId);
            }
        });
        if (condition == "mismatch")
            await Assert.ThrowsAsync<InvalidDataException>(() => UserManager6CreateCoordinator.ExecuteForQualificationAsync(
                file.Path, id, stream, observeAfterAcknowledgement: true));
        else
        {
            var result = await UserManager6CreateCoordinator.ExecuteForQualificationAsync(
                file.Path, id, stream, observeAfterAcknowledgement: true);
            Assert.Equal(condition == "uncertain" ? UserManager6CoordinationOutcome.Indeterminate :
                UserManager6CoordinationOutcome.Acknowledged, result);
        }
        Assert.Equal(1, adds);
        Assert.Equal(condition == "uncertain" ? 1 : 2, versionReads);
        var stored = new UserManager6CreateJournal(file.Path).ReadCreationEvidence(id);
        if (condition == "uncertain") Assert.Null(stored);
        else
        {
            Assert.NotNull(stored);
            Assert.Equal(condition == "bare" ? null : "*1", stored.ReturnedId);
            Assert.Equal(condition is "match" or "bare" ? "*1" : null, stored.ObservedId);
            Assert.Equal(UserManager6CreateState.Acknowledged, journal.Read(id)!.State);
        }
        Assert.False(journal.TryBeginBoundDispatch(id));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void CreationEvidenceIsImmutableAndRestoreCannotLoseIt()
    {
        using var file = new TestFile();
        using var before = new TestFile();
        using var after = new TestFile();
        Guid id = SeedSecretIntent(file.Path);
        new UserManager6VoucherSecretStore(file.Path).Save(id, "synthetic"u8);
        var journal = new UserManager6CreateJournal(file.Path);
        Assert.True(journal.TryBeginBoundDispatch(id));
        Assert.True(journal.TryRecordAcknowledgement(id, new(UserManager6CreateWireOutcome.Acknowledged, "*1")));
        Assert.False(journal.TryRecordAcknowledgement(id, new(UserManager6CreateWireOutcome.Acknowledged, "*2")));
        Assert.Throws<InvalidOperationException>(() => journal.RecordDisabledObservation(id, new("*2", true)));
        Assert.Throws<InvalidOperationException>(() => journal.RecordDisabledObservation(id, new("*1", false)));
        // Create consistent snapshots using SQLite's backup API rather than copying WAL files.
        using (var c = DatabaseStore.Open(file.Path))
        using (var destination = before.OpenRaw()) c.BackupDatabase(destination);
        journal.RecordDisabledObservation(id, new("*1", true));
        Assert.Throws<SqliteException>(() => journal.RecordDisabledObservation(id, new("*1", true)));
        using (var c = DatabaseStore.Open(file.Path))
        {
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE um6_create_evidence SET RemoteId='*2';"));
            Assert.Throws<SqliteException>(() => Execute(c, "DELETE FROM um6_create_evidence;"));
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT OR REPLACE INTO um6_create_evidence SELECT * FROM um6_create_evidence;"));
            using var destination = after.OpenRaw();
            c.BackupDatabase(destination);
        }
        Assert.Throws<InvalidOperationException>(() => UserManager6CreateJournal.RequireEquivalentEvidenceForRestore(file.Path, before.Path));
        Assert.Throws<InvalidOperationException>(() => UserManager6CreateJournal.RequireEquivalentEvidenceForRestore(before.Path, file.Path));
        UserManager6CreateJournal.RequireEquivalentEvidenceForRestore(file.Path, after.Path);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void FailedEvidenceInsertRollsBackAcknowledgementAndLegacyAckIsNotBackfilled()
    {
        using var file = new TestFile();
        Guid id = SeedSecretIntent(file.Path);
        new UserManager6VoucherSecretStore(file.Path).Save(id, "synthetic"u8);
        var journal = new UserManager6CreateJournal(file.Path);
        Assert.True(journal.TryBeginBoundDispatch(id));
        using (var c = DatabaseStore.Open(file.Path))
            Execute(c, "CREATE TRIGGER synthetic_evidence_failure BEFORE INSERT ON um6_create_evidence BEGIN SELECT RAISE(ABORT,'synthetic'); END;");
        Assert.Throws<SqliteException>(() => journal.TryRecordAcknowledgement(id,
            new(UserManager6CreateWireOutcome.Acknowledged, "*1")));
        Assert.Equal(UserManager6CreateState.DispatchStarted, journal.Read(id)!.State);
        Assert.Null(journal.ReadCreationEvidence(id));
        // The previous state-only API is retained for existing synthetic legacy tests.
        Assert.True(journal.TryMarkAcknowledged(id));
        Assert.Null(journal.ReadCreationEvidence(id));
        Assert.Throws<InvalidOperationException>(() => journal.RecordDisabledObservation(id, new("*1", false)));
        Assert.False(journal.TryBeginBoundDispatch(id));
    }

    [Theory]
    [InlineData("started")]
    [InlineData("indeterminate")]
    [InlineData("legacy-ack")]
    [InlineData("ack")]
    [SupportedOSPlatform("windows")]
    public void RecoveryEvidenceRetainsOriginalStateAndNeverFabricatesReceipt(string state)
    {
        using var file = new TestFile();
        Guid id = SeedSecretIntent(file.Path);
        new UserManager6VoucherSecretStore(file.Path).Save(id, "synthetic"u8);
        var journal = new UserManager6CreateJournal(file.Path);
        Assert.True(journal.TryBeginBoundDispatch(id));
        if (state == "indeterminate") Assert.True(journal.TryMarkIndeterminate(id));
        if (state == "legacy-ack") Assert.True(journal.TryMarkAcknowledged(id));
        if (state == "ack") Assert.True(journal.TryRecordAcknowledgement(id, new(UserManager6CreateWireOutcome.Acknowledged, "*1")));
        var prior = journal.ReadBoundRecoveryScope(id);
        Assert.False(journal.TryRecordRecoveryObservation(new(prior, null)));
        Assert.True(journal.TryRecordRecoveryObservation(new(prior, new("*1", prior.ExpectedRemoteId is not null))));
        var stored = journal.ReadBoundRecoveryScope(id);
        Assert.NotNull(stored.Recovery);
        Assert.Equal(prior.State, stored.Recovery.StateAtObservation);
        Assert.Equal("*1", stored.ExpectedRemoteId);
        Assert.Equal(prior.Evidence, stored.Evidence);
        Assert.Equal(prior.State, journal.Read(id)!.State);
        Assert.False(journal.TryRecordRecoveryObservation(new(stored, null)));
        Assert.False(journal.TryRecordRecoveryObservation(new(stored, new("*1", true))));
        Assert.Throws<InvalidOperationException>(() => journal.TryRecordRecoveryObservation(new(stored, new("*2", true))));
        Assert.Throws<InvalidOperationException>(() => journal.TryRecordRecoveryObservation(new(prior, new("*1", prior.ExpectedRemoteId is not null))));
        Assert.False(journal.TryBeginBoundDispatch(id));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void RecoveryEvidenceRejectsLateConflictingAcknowledgementAndCannotBeRolledBack()
    {
        using var file = new TestFile();
        using var earlier = new TestFile();
        using var identical = new TestFile();
        Guid id = SeedSecretIntent(file.Path);
        new UserManager6VoucherSecretStore(file.Path).Save(id, "synthetic"u8);
        var journal = new UserManager6CreateJournal(file.Path);
        Assert.True(journal.TryBeginBoundDispatch(id));
        using (var c = DatabaseStore.Open(file.Path))
        using (var destination = earlier.OpenRaw()) c.BackupDatabase(destination);
        var scope = journal.ReadBoundRecoveryScope(id);
        Assert.True(journal.TryRecordRecoveryObservation(new(scope, new("*1", false))));
        Assert.Throws<SqliteException>(() => journal.TryRecordAcknowledgement(id,
            new(UserManager6CreateWireOutcome.Acknowledged, "*2")));
        Assert.Equal(UserManager6CreateState.DispatchStarted, journal.Read(id)!.State);
        Assert.Null(journal.ReadCreationEvidence(id));
        using (var c = DatabaseStore.Open(file.Path))
        {
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE um6_recovery_evidence SET RemoteId='*2';"));
            Assert.Throws<SqliteException>(() => Execute(c, "DELETE FROM um6_recovery_evidence;"));
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT OR REPLACE INTO um6_recovery_evidence SELECT * FROM um6_recovery_evidence;"));
            using var destination = identical.OpenRaw();
            c.BackupDatabase(destination);
        }
        Assert.Throws<InvalidOperationException>(() => UserManager6CreateJournal.RequireEquivalentRecoveryForRestore(file.Path, earlier.Path));
        Assert.Throws<InvalidOperationException>(() => UserManager6CreateJournal.RequireEquivalentRecoveryForRestore(earlier.Path, file.Path));
        UserManager6CreateJournal.RequireEquivalentRecoveryForRestore(file.Path, identical.Path);
        Assert.True(journal.TryRecordAcknowledgement(id, new(UserManager6CreateWireOutcome.Acknowledged, "*1")));
        Assert.Equal(UserManager6CreateState.DispatchStarted, journal.ReadBoundRecoveryScope(id).Recovery!.StateAtObservation);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void RecoveryEvidenceRejectsScopeDriftBeforePersistence()
    {
        using var file = new TestFile();
        Guid id = SeedSecretIntent(file.Path);
        new UserManager6VoucherSecretStore(file.Path).Save(id, "synthetic"u8);
        var journal = new UserManager6CreateJournal(file.Path);
        Assert.True(journal.TryBeginBoundDispatch(id));
        var scope = journal.ReadBoundRecoveryScope(id);
        Assert.True(journal.TryMarkIndeterminate(id));
        Assert.Throws<InvalidOperationException>(() => journal.TryRecordRecoveryObservation(new(scope, new("*1", false))));
        Assert.Null(journal.ReadBoundRecoveryScope(id).Recovery);
    }

    private static UserManager6ProfileLinkReadEvidence MatchingProfileEvidence(UserManager6ProfileLinkScope scope) =>
        new(UserManager6ProfileLinkReadState.BothVisible, new(scope.Creation.ExpectedRemoteId!, true),
            new(scope.ProfileOwner, scope.ProfileName, null, null), string.Empty);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [SupportedOSPlatform("windows")]
    public void ProfileLinkClaimIsDurableOneShotAndRestoreCannotRearm(bool acknowledged)
    {
        var outcome = acknowledged ? UserManager6ProfileLinkState.Acknowledged :
            UserManager6ProfileLinkState.Indeterminate;
        using var file = new TestFile();
        using var before = new TestFile();
        using var after = new TestFile();
        Guid id = SeedSecretIntent(file.Path);
        new UserManager6VoucherSecretStore(file.Path).Save(id, "synthetic"u8);
        var journal = new UserManager6CreateJournal(file.Path);
        Assert.True(journal.TryBeginBoundDispatch(id));
        Assert.True(journal.TryMarkIndeterminate(id));
        Assert.True(journal.TryRecordRecoveryObservation(new(journal.ReadBoundRecoveryScope(id), new("*1", false))));
        var scope = journal.ReadProfileLinkScope(id);
        var evidence = MatchingProfileEvidence(scope);
        using (var c = DatabaseStore.Open(file.Path))
        using (var destination = before.OpenRaw()) c.BackupDatabase(destination);
        Assert.True(journal.TryClaimProfileLink(scope, evidence));
        Assert.False(new UserManager6CreateJournal(file.Path).TryClaimProfileLink(scope, evidence));
        Assert.Equal(UserManager6ProfileLinkState.DispatchStarted, journal.ReadProfileLinkEntry(id)!.State);
        Assert.True(journal.TryRecordProfileLinkResult(id, outcome));
        Assert.False(journal.TryRecordProfileLinkResult(id, outcome));
        Assert.False(journal.TryClaimProfileLink(scope, evidence));
        Assert.Equal(outcome, journal.ReadProfileLinkEntry(id)!.State);
        Assert.Equal(UserManager6CreateState.Indeterminate, journal.Read(id)!.State);
        using (var c = DatabaseStore.Open(file.Path))
        {
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE um6_profile_link_journal SET State=2;"));
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE um6_profile_link_journal SET RemoteId='*2';"));
            Assert.Throws<SqliteException>(() => Execute(c, "DELETE FROM um6_profile_link_journal;"));
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT OR REPLACE INTO um6_profile_link_journal SELECT * FROM um6_profile_link_journal;"));
            using var destination = after.OpenRaw();
            c.BackupDatabase(destination);
        }
        Assert.Throws<InvalidOperationException>(() => UserManager6CreateJournal.RequireEquivalentProfileLinksForRestore(file.Path, before.Path));
        Assert.Throws<InvalidOperationException>(() => UserManager6CreateJournal.RequireEquivalentProfileLinksForRestore(before.Path, file.Path));
        UserManager6CreateJournal.RequireEquivalentProfileLinksForRestore(file.Path, after.Path);
    }

    [Theory]
    [InlineData("in-flight")]
    [InlineData("missing-profile")]
    [InlineData("wrong-owner")]
    [InlineData("wrong-id")]
    [InlineData("drift")]
    [InlineData("unknown-current")]
    [InlineData("whitespace-current")]
    [InlineData("same-current")]
    [InlineData("other-current")]
    [SupportedOSPlatform("windows")]
    public void ProfileLinkClaimRejectsUnsafeOrStaleEvidence(string condition)
    {
        using var file = new TestFile();
        Guid id = SeedSecretIntent(file.Path);
        new UserManager6VoucherSecretStore(file.Path).Save(id, "synthetic"u8);
        var journal = new UserManager6CreateJournal(file.Path);
        Assert.True(journal.TryBeginBoundDispatch(id));
        if (condition != "in-flight") Assert.True(journal.TryMarkIndeterminate(id));
        Assert.True(journal.TryRecordRecoveryObservation(new(journal.ReadBoundRecoveryScope(id), new("*1", false))));
        var scope = journal.ReadProfileLinkScope(id);
        var evidence = MatchingProfileEvidence(scope);
        evidence = condition switch
        {
            "missing-profile" => evidence with { State = UserManager6ProfileLinkReadState.ProfileNotVisible, Profile = null },
            "wrong-owner" => evidence with { Profile = new("other", scope.ProfileName, null, null) },
            "wrong-id" => evidence with { Account = new("*2", true) },
            "unknown-current" => evidence with { ActualProfile = null },
            "whitespace-current" => evidence with { ActualProfile = " " },
            "same-current" => evidence with { ActualProfile = scope.ProfileName },
            "other-current" => evidence with { ActualProfile = "other-day" },
            _ => evidence
        };
        if (condition == "drift")
        {
            using var c = DatabaseStore.Open(file.Path);
            Execute(c, "UPDATE plans SET Name='changed';");
        }
        Assert.Throws<InvalidOperationException>(() => journal.TryClaimProfileLink(scope, evidence));
        Assert.Null(journal.ReadProfileLinkEntry(id));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void ConcurrentProfileLinkClaimsHaveExactlyOneWinner()
    {
        using var file = new TestFile();
        Guid id = SeedSecretIntent(file.Path);
        new UserManager6VoucherSecretStore(file.Path).Save(id, "synthetic"u8);
        var journal = new UserManager6CreateJournal(file.Path);
        Assert.True(journal.TryBeginBoundDispatch(id));
        Assert.True(journal.TryMarkIndeterminate(id));
        Assert.True(journal.TryRecordRecoveryObservation(new(journal.ReadBoundRecoveryScope(id), new("*1", false))));
        var scope = journal.ReadProfileLinkScope(id);
        var evidence = MatchingProfileEvidence(scope);
        int winners = 0;
        Parallel.For(0, 8, _ =>
        {
            if (new UserManager6CreateJournal(file.Path).TryClaimProfileLink(scope, evidence))
                Interlocked.Increment(ref winners);
        });
        Assert.Equal(1, winners);
        Assert.Equal(UserManager6ProfileLinkState.DispatchStarted, journal.ReadProfileLinkEntry(id)!.State);
        Assert.Equal(UserManager6CreateState.Indeterminate, journal.Read(id)!.State);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void ProfileLinkReviewQueueScopesPaginatesAndRetainsDriftedClaims()
    {
        using var file = new TestFile();
        Guid first = SeedSecretIntent(file.Path);
        var journal = new UserManager6CreateJournal(file.Path);
        Guid router = journal.Read(first)!.RouterId;
        Guid otherRouter;
        Guid[] ids = new Guid[3];
        Guid otherId;
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var db = Context(c))
        {
            var original = db.Reservations.Single();
            for (int i = 0; i < ids.Length; i++)
            {
                var extra = new VoucherReservation
                {
                    BackendId = original.BackendId, BatchId = original.BatchId, Username = "link-" + i
                };
                ids[i] = extra.Id;
                db.Reservations.Add(extra);
            }
            var remote = new Router { SiteId = db.Sites.Single().Id, Name = "other-link-router" };
            var backend = new Backend { RouterId = remote.Id, Kind = BackendKind.UserManager6 };
            var plan = new Plan { BackendId = backend.Id, Name = "day" };
            var batch = new VoucherBatch { BackendId = backend.Id, PlanId = plan.Id };
            var other = new VoucherReservation { BackendId = backend.Id, BatchId = batch.Id, Username = "001" };
            db.AddRange(remote, backend, plan, batch, other);
            db.SaveChanges();
            otherRouter = remote.Id;
            otherId = other.Id;
        }
        using (var ca = CreateEnrollmentCa())
            new RouterTargetStore(file.Path).Enroll(otherRouter, "other-router.test", 8729, "other-router.test",
                new string('B',64), ca.RawData);
        foreach (Guid id in ids.Append(otherId))
        {
            journal.Prepare(id, "admin");
            journal.PrepareBoundIntent(id, "admin", "day");
        }

        void Claim(Guid id, UserManager6ProfileLinkState state)
        {
            new UserManager6VoucherSecretStore(file.Path).Save(id, "synthetic"u8);
            Assert.True(journal.TryBeginBoundDispatch(id));
            Assert.True(journal.TryMarkIndeterminate(id));
            Assert.True(journal.TryRecordRecoveryObservation(new(journal.ReadBoundRecoveryScope(id), new("*1", false))));
            var scope = journal.ReadProfileLinkScope(id);
            Assert.True(journal.TryClaimProfileLink(scope, MatchingProfileEvidence(scope)));
            if (state != UserManager6ProfileLinkState.DispatchStarted)
                Assert.True(journal.TryRecordProfileLinkResult(id, state));
        }
        Claim(first, UserManager6ProfileLinkState.DispatchStarted);
        Claim(ids[0], UserManager6ProfileLinkState.Indeterminate);
        Claim(ids[1], UserManager6ProfileLinkState.Acknowledged);
        Claim(otherId, UserManager6ProfileLinkState.Indeterminate);

        var counts = journal.ReadProfileLinkCounts(router);
        Assert.Equal(new UserManager6ProfileLinkCounts(1, 1, 1), counts);
        Assert.Equal(3L, counts.RequiresReview);
        Assert.Equal(new UserManager6ProfileLinkCounts(0, 1, 0), journal.ReadProfileLinkCounts(otherRouter));
        Assert.Equal(otherId, Assert.Single(journal.ReadProfileLinkReviewPage(otherRouter).Rows).Entry.ReservationId);
        using (var c = DatabaseStore.OpenExisting(file.Path))
            Execute(c, "UPDATE voucher_reservations SET Username='changed' WHERE Username='link-0';");
        var page = journal.ReadProfileLinkReviewPage(router, pageSize: 2);
        Assert.Equal(2, page.Rows.Count);
        Assert.NotNull(page.NextAfterReservationId);
        var next = journal.ReadProfileLinkReviewPage(router, page.NextAfterReservationId, 2);
        Assert.Null(next.NextAfterReservationId);
        Assert.Single(next.Rows);
        var rows = page.Rows.Concat(next.Rows).ToArray();
        Assert.Equal(3, rows.Select(row => row.Entry.ReservationId).Distinct().Count());
        Assert.All(rows, row =>
        {
            Assert.Equal(router, row.RouterId);
            Assert.Equal(row.Entry.ReservationId != ids[0], row.LocalScopeMatches);
            Assert.Equal(row.Entry, journal.ReadProfileLinkEntry(row.Entry.ReservationId));
        });
        Assert.DoesNotContain(rows, row => row.Entry.ReservationId == ids[2] || row.Entry.ReservationId == otherId);
        Assert.Equal(counts, journal.ReadProfileLinkCounts(router));
        Assert.Empty(journal.ReadProfileLinkReviewPage(Guid.NewGuid()).Rows);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(501)]
    public void ProfileLinkReviewQueueRejectsUnboundedPages(int pageSize)
    {
        using var file = new TestFile();
        var journal = new UserManager6CreateJournal(file.Path);
        Assert.Throws<ArgumentOutOfRangeException>(() => journal.ReadProfileLinkReviewPage(Guid.NewGuid(), pageSize: pageSize));
    }

    [Fact]
    public void ProfileLinkReviewQueueDoesNotCreateOrMigrateDatabase()
    {
        using var file = new TestFile();
        var journal = new UserManager6CreateJournal(file.Path);
        Assert.Throws<SqliteException>(() => journal.ReadProfileLinkCounts(Guid.NewGuid()));
        Assert.False(File.Exists(file.Path));
        using (var c = DatabaseStore.Open(file.Path)) RecreateLegacyFixture(c, 10);
        Assert.Throws<InvalidDataException>(() => journal.ReadProfileLinkReviewPage(Guid.NewGuid()));
        using var raw = file.OpenRaw();
        Assert.Equal(10L, Scalar(raw, "PRAGMA user_version;"));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void ProfileLinkReviewQueueTraversesTenThousandSyntheticClaimsWithoutLoss()
    {
        using var file = new TestFile();
        Guid seed = SeedSecretIntent(file.Path);
        var journal = new UserManager6CreateJournal(file.Path);
        Guid router = journal.Read(seed)!.RouterId;
        // Test-only bulk fixture. All production SQLite constraints/triggers remain
        // enabled. The one-byte envelope is deliberately NOT a usable credential;
        // the review queue checks local relationships, never decrypts a secret.
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var tx = c.BeginTransaction(deferred: false))
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                WITH RECURSIVE seq(n) AS (
                    VALUES(1) UNION ALL SELECT n+1 FROM seq WHERE n<10000
                )
                INSERT INTO voucher_reservations(Id,BackendId,BatchId,Username)
                SELECT printf('00000000-0000-0000-0000-%012d',n),v.BackendId,v.BatchId,printf('scale-%05d',n)
                FROM seq CROSS JOIN voucher_reservations v WHERE v.Id=$seed;
                INSERT INTO um6_create_journal(ReservationId,BackendId,RouterId,Customer,Username,State)
                SELECT v.Id,v.BackendId,j.RouterId,j.Customer,v.Username,1
                FROM voucher_reservations v CROSS JOIN um6_create_journal j
                WHERE j.ReservationId=$seed AND v.Username LIKE 'scale-%';
                INSERT INTO um6_create_intents(ReservationId,BatchId,PlanId,PlanName,LeafSha256,ProfileOwner,ProfileName)
                SELECT j.ReservationId,i.BatchId,i.PlanId,i.PlanName,i.LeafSha256,i.ProfileOwner,i.ProfileName
                FROM um6_create_journal j CROSS JOIN um6_create_intents i
                WHERE i.ReservationId=$seed AND j.Username LIKE 'scale-%';
                INSERT INTO um6_voucher_secrets(ReservationId,PasswordEnvelope)
                SELECT ReservationId,X'01' FROM um6_create_journal WHERE Username LIKE 'scale-%';
                UPDATE um6_create_journal SET State=2 WHERE Username LIKE 'scale-%';
                UPDATE um6_create_journal SET State=3 WHERE Username LIKE 'scale-%';
                INSERT INTO um6_recovery_evidence(ReservationId,StateAtObservation,RemoteId)
                SELECT ReservationId,3,printf('*%X',CAST(substr(Username,7) AS INTEGER))
                FROM um6_create_journal WHERE Username LIKE 'scale-%';
                INSERT INTO um6_profile_link_journal(ReservationId,RemoteId,State)
                SELECT r.ReservationId,r.RemoteId,2 FROM um6_recovery_evidence r
                JOIN um6_create_journal j ON j.ReservationId=r.ReservationId WHERE j.Username LIKE 'scale-%';
                UPDATE um6_profile_link_journal SET State=3 WHERE ReservationId IN (
                    SELECT ReservationId FROM um6_create_journal WHERE Username LIKE 'scale-%'
                        AND CAST(substr(Username,7) AS INTEGER)%3=1);
                UPDATE um6_profile_link_journal SET State=4 WHERE ReservationId IN (
                    SELECT ReservationId FROM um6_create_journal WHERE Username LIKE 'scale-%'
                        AND CAST(substr(Username,7) AS INTEGER)%3=2);
                UPDATE voucher_reservations SET Username='drift-' || substr(Username,7)
                WHERE Username LIKE 'scale-%' AND CAST(substr(Username,7) AS INTEGER)%1000=0;
                """;
            cmd.Parameters.AddWithValue("$seed", seed);
            cmd.ExecuteNonQuery();
            tx.Commit();
        }

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var expected = new UserManager6ProfileLinkCounts(3333, 3334, 3333);
        Assert.Equal(expected, journal.ReadProfileLinkCounts(router));
        var seen = new HashSet<Guid>();
        int pages = 0, drifted = 0, started = 0, uncertain = 0, acknowledged = 0;
        Guid? cursor = null;
        do
        {
            var page = journal.ReadProfileLinkReviewPage(router, cursor, 500);
            Assert.Equal(500, page.Rows.Count);
            foreach (var row in page.Rows)
            {
                Assert.Equal(router, row.RouterId);
                Assert.True(seen.Add(row.Entry.ReservationId), "Repeated keyset row.");
                int n = int.Parse(row.Username.AsSpan(6), System.Globalization.CultureInfo.InvariantCulture);
                Assert.Equal("*" + n.ToString("X", System.Globalization.CultureInfo.InvariantCulture), row.Entry.RemoteId);
                Assert.Equal(n % 1000 != 0, row.LocalScopeMatches);
                if (!row.LocalScopeMatches) drifted++;
                switch (row.Entry.State)
                {
                    case UserManager6ProfileLinkState.DispatchStarted: started++; break;
                    case UserManager6ProfileLinkState.Indeterminate: uncertain++; break;
                    case UserManager6ProfileLinkState.Acknowledged: acknowledged++; break;
                    default: throw new InvalidDataException("Unexpected synthetic link state.");
                }
            }
            cursor = page.NextAfterReservationId;
            Assert.InRange(++pages, 1, 20);
        } while (cursor.HasValue);
        Assert.Equal(20, pages);
        Assert.Equal(10000, seen.Count);
        Assert.Equal(10, drifted);
        Assert.Equal(expected, new UserManager6ProfileLinkCounts(started, uncertain, acknowledged));
        Assert.Equal(expected, journal.ReadProfileLinkCounts(router));
        Assert.Null(journal.ReadProfileLinkEntry(seed));
        clock.Stop();
        Console.WriteLine($"UM6 synthetic review: {seen.Count} rows / {pages} pages / {clock.ElapsedMilliseconds} ms (excluding fixture setup).");
    }

    [Fact]
    public void Um7IntentIsImmutableAndRestoreCannotLoseIt()
    {
        using var file = new TestFile();
        using var before = new TestFile();
        using var identical = new TestFile();
        Guid id = SeedReservation(file.Path, BackendKind.UserManager7);
        Guid router;
        using (var c = DatabaseStore.Open(file.Path))
        using (var db = Context(c)) router = db.Routers.Single().Id;
        EnrollIntentTarget(file.Path, router);
        using (var c = DatabaseStore.Open(file.Path))
        using (var copy = before.OpenRaw()) c.BackupDatabase(copy);
        var store = new UserManager7CreateIntentStore(file.Path);
        var intent = store.Prepare(id, "day", "voucher");
        Assert.Equal(router, intent.RouterId);
        Assert.Equal("001", intent.Username);
        Assert.Equal("day", intent.PlanName);
        Assert.Equal("voucher", intent.GroupName);
        Assert.Equal(new string('A',64), intent.LeafSha256);
        Assert.Equal(intent, new UserManager7CreateIntentStore(file.Path).Read(id));
        Assert.Throws<SqliteException>(() => store.Prepare(id, "other", "voucher"));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        {
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE um7_create_intents SET GroupName='other';"));
            Assert.Throws<SqliteException>(() => Execute(c, "DELETE FROM um7_create_intents;"));
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT OR REPLACE INTO um7_create_intents SELECT * FROM um7_create_intents;"));
            using var copy = identical.OpenRaw();
            c.BackupDatabase(copy);
        }
        UserManager7CreateIntentStore.RequireEquivalentForRestore(file.Path, identical.Path);
        Assert.Throws<InvalidOperationException>(() => UserManager7CreateIntentStore.RequireEquivalentForRestore(file.Path, before.Path));
        Assert.Throws<InvalidOperationException>(() => UserManager7CreateIntentStore.RequireEquivalentForRestore(before.Path, file.Path));
    }

    [Theory]
    [InlineData("wrong-backend")]
    [InlineData("no-target")]
    [InlineData("bad-profile")]
    [InlineData("bad-group")]
    public void Um7IntentRejectsInvalidLocalPreparation(string condition)
    {
        using var file = new TestFile();
        Guid id = SeedReservation(file.Path, condition == "wrong-backend" ? BackendKind.UserManager6 : BackendKind.UserManager7);
        Guid router;
        using (var c = DatabaseStore.Open(file.Path))
        using (var db = Context(c)) router = db.Routers.Single().Id;
        if (condition != "no-target") EnrollIntentTarget(file.Path, router);
        var store = new UserManager7CreateIntentStore(file.Path);
        if (condition is "bad-profile" or "bad-group")
            Assert.Throws<ArgumentException>(() => store.Prepare(id, condition == "bad-profile" ? " " : "day",
                condition == "bad-group" ? " bad" : "voucher"));
        else Assert.Throws<InvalidOperationException>(() => store.Prepare(id, "day", "voucher"));
        Assert.Null(store.Read(id));
    }

    [Fact]
    public void Um7IntentRetainsOriginalUsernameAndRejectsCrossFamilyReservation()
    {
        using var file = new TestFile();
        Guid id = SeedReservation(file.Path, BackendKind.UserManager7);
        Guid router;
        using (var c = DatabaseStore.Open(file.Path))
        using (var db = Context(c)) router = db.Routers.Single().Id;
        EnrollIntentTarget(file.Path, router);
        var store = new UserManager7CreateIntentStore(file.Path);
        var intent = store.Prepare(id, "day", "voucher");
        using (var c = DatabaseStore.OpenExisting(file.Path))
        {
            Execute(c, "UPDATE voucher_reservations SET Username='changed';");
            Execute(c, "UPDATE backends SET Kind=2;");
        }
        Assert.Equal(intent, store.Read(id));
        Assert.Throws<SqliteException>(() => new UserManager6CreateJournal(file.Path).Prepare(id, "admin"));
        Assert.Null(new UserManager6CreateJournal(file.Path).Read(id));
        Assert.Throws<InvalidOperationException>(() => UserManager7CreateIntentStore.RequireEquivalentForRestore(file.Path, file.Path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SupportedOSPlatform("windows")]
    public void Um7VoucherSecretRoundTripsAndCannotBeReplaced(bool empty)
    {
        using var file = new TestFile();
        using var before = new TestFile();
        using var identical = new TestFile();
        Guid id = SeedUm7SecretIntent(file.Path);
        var store = new UserManager7VoucherSecretStore(file.Path);
        Assert.Null(store.Load(id));
        using (var c = DatabaseStore.Open(file.Path))
        using (var copy = before.OpenRaw()) c.BackupDatabase(copy);
        byte[] secret = empty ? [] : Encoding.UTF8.GetBytes("synthetic-كرت=001");
        store.Save(id, secret);
        using var lease = store.Load(id)!;
        Assert.True(secret.AsSpan().SequenceEqual(lease.Password.Span));
        var borrowed = lease.Password;
        lease.Dispose();
        Assert.All(borrowed.ToArray(), b => Assert.Equal((byte)0, b));
        Assert.Throws<ObjectDisposedException>(() => { _ = lease.Password; });
        Assert.Throws<SqliteException>(() => store.Save(id, "replacement"u8));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        {
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE um7_voucher_secrets SET PasswordEnvelope=X'00';"));
            Assert.Throws<SqliteException>(() => Execute(c, "DELETE FROM um7_voucher_secrets;"));
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT OR REPLACE INTO um7_voucher_secrets SELECT * FROM um7_voucher_secrets;"));
            using var copy = identical.OpenRaw();
            c.BackupDatabase(copy);
        }
        UserManager7VoucherSecretStore.RequireEquivalentForRestore(file.Path, identical.Path);
        Assert.Throws<InvalidOperationException>(() => UserManager7VoucherSecretStore.RequireEquivalentForRestore(file.Path, before.Path));
        Assert.Throws<InvalidOperationException>(() => UserManager7VoucherSecretStore.RequireEquivalentForRestore(before.Path, file.Path));
        CryptographicOperations.ZeroMemory(secret);
    }

    [Theory]
    [InlineData("wrong-purpose")]
    [InlineData("wrong-reservation")]
    [InlineData("tampered")]
    [SupportedOSPlatform("windows")]
    public void Um7VoucherSecretRejectsWrongContextAndTampering(string condition)
    {
        using var file = new TestFile();
        Guid id = SeedUm7SecretIntent(file.Path);
        byte[] envelope = RouterCredentialProtector.Protect(condition == "wrong-reservation" ? Guid.NewGuid() : id,
            condition == "wrong-purpose" ? "um6-voucher-password/v1" : "um7-voucher-password/v1", "synthetic"u8);
        if (condition == "tampered") envelope[^1] ^= 1;
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO um7_voucher_secrets(ReservationId,PasswordEnvelope) VALUES($id,$secret);";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.Add("$secret", SqliteType.Blob).Value = envelope;
            cmd.ExecuteNonQuery();
        }
        Assert.Throws<CryptographicException>(() => new UserManager7VoucherSecretStore(file.Path).Load(id));
    }

    [Theory]
    [InlineData("no-intent")]
    [InlineData("invalid-utf8")]
    [InlineData("control")]
    [InlineData("too-long")]
    [SupportedOSPlatform("windows")]
    public void Um7VoucherSecretRejectsInvalidPreparation(string condition)
    {
        using var file = new TestFile();
        Guid id = condition == "no-intent" ? SeedReservation(file.Path, BackendKind.UserManager7) : SeedUm7SecretIntent(file.Path);
        var store = new UserManager7VoucherSecretStore(file.Path);
        if (condition == "no-intent")
            Assert.Throws<SqliteException>(() => store.Save(id, "synthetic"u8));
        else
        {
            byte[] bytes = condition switch { "invalid-utf8" => [255], "control" => [0], _ => new byte[4097] };
            Assert.Throws<ArgumentException>(() => store.Save(id, bytes));
        }
        Assert.Null(store.Load(id));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Um7VoucherSecretRefusesDriftedIntent()
    {
        using var file = new TestFile();
        Guid id = SeedUm7SecretIntent(file.Path);
        var store = new UserManager7VoucherSecretStore(file.Path);
        store.Save(id, "synthetic"u8);
        using (var c = DatabaseStore.OpenExisting(file.Path))
            Execute(c, "UPDATE voucher_reservations SET Username='changed';");
        Assert.Throws<InvalidOperationException>(() => store.Load(id));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Um7ClaimIsDurableAndCannotBeRearmedByRestoreOrSql()
    {
        using var file = new TestFile();
        using var before = new TestFile();
        using var claimed = new TestFile();
        using var identical = new TestFile();
        Guid id = SeedUm7SecretIntent(file.Path);
        new UserManager7VoucherSecretStore(file.Path).Save(id, "synthetic"u8);
        var journal = new UserManager7CreateClaimStore(file.Path);
        Assert.Null(journal.Read(id));
        using (var c = DatabaseStore.Open(file.Path))
        using (var copy = before.OpenRaw()) c.BackupDatabase(copy);
        using (var lease = journal.TryClaimForQualification(id))
        {
            Assert.NotNull(lease);
            Assert.True("synthetic"u8.SequenceEqual(lease.Password.Span));
            Assert.Equal(UserManager7CreateClaimState.DispatchStarted, new UserManager7CreateClaimStore(file.Path).Read(id));
        }
        Assert.Null(new UserManager7CreateClaimStore(file.Path).TryClaimForQualification(id));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = claimed.OpenRaw()) c.BackupDatabase(copy);
        Assert.True(journal.TryMarkIndeterminate(id));
        Assert.False(journal.TryMarkIndeterminate(id));
        Assert.Equal(UserManager7CreateClaimState.Indeterminate, journal.Read(id));
        Assert.Null(journal.TryClaimForQualification(id));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        {
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE um7_create_claims SET State=2;"));
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE um7_create_claims SET State=4;"));
            Assert.Throws<SqliteException>(() => Execute(c, "DELETE FROM um7_create_claims;"));
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT OR REPLACE INTO um7_create_claims SELECT ReservationId,2 FROM um7_create_claims;"));
            using var copy = identical.OpenRaw();
            c.BackupDatabase(copy);
        }
        UserManager7CreateClaimStore.RequireEquivalentForRestore(file.Path, identical.Path);
        Assert.Throws<InvalidOperationException>(() => UserManager7CreateClaimStore.RequireEquivalentForRestore(file.Path, before.Path));
        Assert.Throws<InvalidOperationException>(() => UserManager7CreateClaimStore.RequireEquivalentForRestore(before.Path, file.Path));
        Assert.Throws<InvalidOperationException>(() => UserManager7CreateClaimStore.RequireEquivalentForRestore(file.Path, claimed.Path));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Um7ConcurrentClaimsHaveExactlyOneWinner()
    {
        using var file = new TestFile();
        Guid id = SeedUm7SecretIntent(file.Path);
        new UserManager7VoucherSecretStore(file.Path).Save(id, "synthetic"u8);
        int winners = 0;
        Parallel.For(0, 8, _ =>
        {
            using var lease = new UserManager7CreateClaimStore(file.Path).TryClaimForQualification(id);
            if (lease is not null) Interlocked.Increment(ref winners);
        });
        Assert.Equal(1, winners);
        Assert.Equal(UserManager7CreateClaimState.DispatchStarted, new UserManager7CreateClaimStore(file.Path).Read(id));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("malformed")]
    [InlineData("drift")]
    [SupportedOSPlatform("windows")]
    public void Um7ClaimDoesNotCommitWithoutUsableBoundSecret(string condition)
    {
        using var file = new TestFile();
        Guid id = SeedUm7SecretIntent(file.Path);
        var journal = new UserManager7CreateClaimStore(file.Path);
        if (condition == "missing")
        {
            Assert.Null(journal.TryClaimForQualification(id));
            using var c = DatabaseStore.OpenExisting(file.Path);
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT INTO um7_create_claims SELECT ReservationId,2 FROM um7_create_intents;"));
        }
        else if (condition == "malformed")
        {
            using (var c = DatabaseStore.OpenExisting(file.Path))
                Execute(c, "INSERT INTO um7_voucher_secrets SELECT ReservationId,X'01' FROM um7_create_intents;");
            Assert.Throws<CryptographicException>(() => journal.TryClaimForQualification(id));
        }
        else
        {
            new UserManager7VoucherSecretStore(file.Path).Save(id, "synthetic"u8);
            using (var c = DatabaseStore.OpenExisting(file.Path))
                Execute(c, "UPDATE voucher_reservations SET Username='changed';");
            Assert.Throws<InvalidOperationException>(() => journal.TryClaimForQualification(id));
        }
        Assert.Null(journal.Read(id));
        Assert.False(journal.TryMarkIndeterminate(id));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("*1A")]
    [SupportedOSPlatform("windows")]
    public void Um7AcknowledgementIsImmutableAndDoesNotRearmClaim(string? remoteId)
    {
        using var file = new TestFile();
        using var before = new TestFile();
        using var identical = new TestFile();
        Guid id = SeedUm7SecretIntent(file.Path);
        new UserManager7VoucherSecretStore(file.Path).Save(id, "synthetic"u8);
        var journal = new UserManager7CreateClaimStore(file.Path);
        using (var lease = journal.TryClaimForQualification(id)) Assert.NotNull(lease);
        Assert.Null(journal.ReadAcknowledgement(id));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = before.OpenRaw()) c.BackupDatabase(copy);
        Assert.True(journal.TryRecordAcknowledgement(id, new(UserManager7CreateWireOutcome.Acknowledged, remoteId)));
        Assert.False(journal.TryRecordAcknowledgement(id, new(UserManager7CreateWireOutcome.Acknowledged, "*2")));
        Assert.Equal(new UserManager7StoredAcknowledgement(remoteId), new UserManager7CreateClaimStore(file.Path).ReadAcknowledgement(id));
        Assert.Equal(UserManager7CreateClaimState.DispatchStarted, journal.Read(id));
        Assert.False(journal.TryMarkIndeterminate(id));
        Assert.Null(journal.TryClaimForQualification(id));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        {
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE um7_create_acknowledgements SET RemoteId='*2';"));
            Assert.Throws<SqliteException>(() => Execute(c, "DELETE FROM um7_create_acknowledgements;"));
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT OR REPLACE INTO um7_create_acknowledgements SELECT ReservationId,'*2' FROM um7_create_acknowledgements;"));
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE um7_create_claims SET State=3;"));
            using var copy = identical.OpenRaw();
            c.BackupDatabase(copy);
        }
        UserManager7CreateClaimStore.RequireEquivalentAcknowledgementsForRestore(file.Path, identical.Path);
        Assert.Throws<InvalidOperationException>(() => UserManager7CreateClaimStore.RequireEquivalentAcknowledgementsForRestore(file.Path, before.Path));
        Assert.Throws<InvalidOperationException>(() => UserManager7CreateClaimStore.RequireEquivalentAcknowledgementsForRestore(before.Path, file.Path));
    }

    [Theory]
    [InlineData("no-claim")]
    [InlineData("indeterminate")]
    [InlineData("bad-receipt")]
    [InlineData("bad-id")]
    [InlineData("drift")]
    [SupportedOSPlatform("windows")]
    public void Um7AcknowledgementRejectsInvalidEvidence(string condition)
    {
        using var file = new TestFile();
        Guid id = SeedUm7SecretIntent(file.Path);
        new UserManager7VoucherSecretStore(file.Path).Save(id, "synthetic"u8);
        var journal = new UserManager7CreateClaimStore(file.Path);
        if (condition != "no-claim")
        {
            using var lease = journal.TryClaimForQualification(id);
            Assert.NotNull(lease);
        }
        if (condition == "indeterminate") Assert.True(journal.TryMarkIndeterminate(id));
        if (condition == "drift")
        {
            using var c = DatabaseStore.OpenExisting(file.Path);
            Execute(c, "UPDATE voucher_reservations SET Username='changed';");
        }
        if (condition == "bad-receipt")
            Assert.Throws<ArgumentException>(() => journal.TryRecordAcknowledgement(id, new(UserManager7CreateWireOutcome.Indeterminate, null)));
        else if (condition == "bad-id")
            Assert.Throws<ArgumentException>(() => journal.TryRecordAcknowledgement(id, new(UserManager7CreateWireOutcome.Acknowledged, "not-id")));
        else if (condition == "drift")
            Assert.Throws<SqliteException>(() => journal.TryRecordAcknowledgement(id, new(UserManager7CreateWireOutcome.Acknowledged, "*1")));
        else
            Assert.False(journal.TryRecordAcknowledgement(id, new(UserManager7CreateWireOutcome.Acknowledged, "*1")));
        Assert.Null(journal.ReadAcknowledgement(id));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Um7AcknowledgementAndIndeterminateRaceHasExactlyOneWinner()
    {
        using var file = new TestFile();
        Guid id = SeedUm7SecretIntent(file.Path);
        new UserManager7VoucherSecretStore(file.Path).Save(id, "synthetic"u8);
        var journal = new UserManager7CreateClaimStore(file.Path);
        using (var lease = journal.TryClaimForQualification(id)) Assert.NotNull(lease);
        bool acknowledged = false, indeterminate = false;
        Parallel.Invoke(
            () => acknowledged = new UserManager7CreateClaimStore(file.Path).TryRecordAcknowledgement(id, new(UserManager7CreateWireOutcome.Acknowledged, "*1")),
            () => indeterminate = new UserManager7CreateClaimStore(file.Path).TryMarkIndeterminate(id));
        Assert.NotEqual(acknowledged, indeterminate);
        Assert.Equal(acknowledged, journal.ReadAcknowledgement(id) is not null);
        Assert.Equal(indeterminate ? UserManager7CreateClaimState.Indeterminate : UserManager7CreateClaimState.DispatchStarted, journal.Read(id));
        Assert.Null(journal.TryClaimForQualification(id));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("*1")]
    [SupportedOSPlatform("windows")]
    public void Um7DisabledObservationIsImmutableAndRestoreCannotLoseIt(string? returned)
    {
        using var file = new TestFile();
        using var before = new TestFile();
        using var identical = new TestFile();
        Guid id = SeedUm7SecretIntent(file.Path);
        new UserManager7VoucherSecretStore(file.Path).Save(id, "synthetic"u8);
        var journal = new UserManager7CreateClaimStore(file.Path);
        using (var lease = journal.TryClaimForQualification(id)) Assert.NotNull(lease);
        Assert.True(journal.TryRecordAcknowledgement(id, new(UserManager7CreateWireOutcome.Acknowledged, returned)));
        var scope = journal.ReadAcknowledgedScope(id);
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = before.OpenRaw()) c.BackupDatabase(copy);
        Assert.False(journal.TryRecordDisabledObservation(new(scope, null)));
        Assert.Null(journal.ReadDisabledObservationId(id));
        var evidence = new UserManager7ReadbackEvidence(scope, new("*1", returned is not null));
        Assert.True(journal.TryRecordDisabledObservation(evidence));
        Assert.False(journal.TryRecordDisabledObservation(evidence));
        Assert.Equal("*1", new UserManager7CreateClaimStore(file.Path).ReadDisabledObservationId(id));
        Assert.Null(journal.TryClaimForQualification(id));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        {
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE um7_disabled_observations SET RemoteId='*2';"));
            Assert.Throws<SqliteException>(() => Execute(c, "DELETE FROM um7_disabled_observations;"));
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT OR REPLACE INTO um7_disabled_observations SELECT * FROM um7_disabled_observations;"));
            using var copy = identical.OpenRaw();
            c.BackupDatabase(copy);
        }
        UserManager7CreateClaimStore.RequireEquivalentDisabledObservationsForRestore(file.Path, identical.Path);
        Assert.Throws<InvalidOperationException>(() => UserManager7CreateClaimStore.RequireEquivalentDisabledObservationsForRestore(file.Path, before.Path));
        Assert.Throws<InvalidOperationException>(() => UserManager7CreateClaimStore.RequireEquivalentDisabledObservationsForRestore(before.Path, file.Path));
    }

    [Theory]
    [InlineData("missing-ack")]
    [InlineData("wrong-id")]
    [InlineData("invalid-id")]
    [InlineData("wrong-flag")]
    [InlineData("wrong-scope")]
    [InlineData("drift")]
    [InlineData("conflict-bare")]
    [SupportedOSPlatform("windows")]
    public void Um7DisabledObservationRejectsUnsafeEvidence(string condition)
    {
        using var file = new TestFile();
        Guid id = SeedUm7SecretIntent(file.Path);
        new UserManager7VoucherSecretStore(file.Path).Save(id, "synthetic"u8);
        var journal = new UserManager7CreateClaimStore(file.Path);
        using (var lease = journal.TryClaimForQualification(id)) Assert.NotNull(lease);
        if (condition == "missing-ack")
        {
            Assert.Throws<InvalidOperationException>(() => journal.ReadAcknowledgedScope(id));
            using var c = DatabaseStore.OpenExisting(file.Path);
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT INTO um7_disabled_observations SELECT ReservationId,'*1' FROM um7_create_claims;"));
            return;
        }
        string? returned = condition == "conflict-bare" ? null : "*1";
        Assert.True(journal.TryRecordAcknowledgement(id, new(UserManager7CreateWireOutcome.Acknowledged, returned)));
        var scope = journal.ReadAcknowledgedScope(id);
        if (condition == "conflict-bare")
        {
            Assert.True(journal.TryRecordDisabledObservation(new(scope, new("*1", false))));
            Assert.Throws<InvalidOperationException>(() => journal.TryRecordDisabledObservation(new(scope, new("*2", false))));
            Assert.Equal("*1", journal.ReadDisabledObservationId(id));
            return;
        }
        if (condition == "wrong-scope")
            scope = scope with { Intent = scope.Intent with { GroupName = "other" } };
        if (condition == "drift")
        {
            using var c = DatabaseStore.OpenExisting(file.Path);
            Execute(c, "UPDATE voucher_reservations SET Username='changed';");
        }
        var evidence = new UserManager7ReadbackEvidence(scope,
            new(condition == "wrong-id" ? "*2" : condition == "invalid-id" ? "bad" : "*1", condition != "wrong-flag"));
        if (condition is "wrong-id" or "invalid-id" or "wrong-flag")
            Assert.Throws<ArgumentException>(() => journal.TryRecordDisabledObservation(evidence));
        else Assert.Throws<InvalidOperationException>(() => journal.TryRecordDisabledObservation(evidence));
        Assert.Null(journal.ReadDisabledObservationId(id));
    }

    [Theory]
    [InlineData("started")]
    [InlineData("indeterminate")]
    [InlineData("no-claim")]
    [InlineData("acknowledged")]
    [InlineData("drift")]
    [SupportedOSPlatform("windows")]
    public void Um7UncertainCreationScopeRequiresUnacknowledgedBoundClaim(string condition)
    {
        using var file = new TestFile();
        Guid id = SeedUm7SecretIntent(file.Path);
        new UserManager7VoucherSecretStore(file.Path).Save(id, "synthetic"u8);
        var journal = new UserManager7CreateClaimStore(file.Path);
        if (condition != "no-claim")
        {
            using var lease = journal.TryClaimForQualification(id);
            Assert.NotNull(lease);
        }
        if (condition == "indeterminate") Assert.True(journal.TryMarkIndeterminate(id));
        if (condition == "acknowledged")
            Assert.True(journal.TryRecordAcknowledgement(id, new(UserManager7CreateWireOutcome.Acknowledged, null)));
        if (condition == "drift")
        {
            using var c = DatabaseStore.OpenExisting(file.Path);
            Execute(c, "UPDATE voucher_reservations SET Username='changed';");
        }
        if (condition is "started" or "indeterminate")
        {
            var scope = journal.ReadUncertainCreationScope(id);
            Assert.Equal(id, scope.Intent.ReservationId);
            Assert.Equal("001", scope.Intent.Username);
            Assert.Equal("voucher", scope.Intent.GroupName);
            Assert.Equal(condition == "started" ? UserManager7CreateClaimState.DispatchStarted :
                UserManager7CreateClaimState.Indeterminate, scope.State);
            Assert.Equal(scope, journal.ReadUncertainCreationScope(id));
            Assert.Null(journal.ReadAcknowledgement(id));
            Assert.Null(journal.ReadDisabledObservationId(id));
            Assert.Null(journal.TryClaimForQualification(id));
        }
        else Assert.Throws<InvalidOperationException>(() => journal.ReadUncertainCreationScope(id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SupportedOSPlatform("windows")]
    public void Um7RecoveryEvidenceIsImmutableAndCannotRearmOrInventAcknowledgement(bool indeterminate)
    {
        using var file = new TestFile();
        using var before = new TestFile();
        using var identical = new TestFile();
        Guid id = SeedUm7SecretIntent(file.Path);
        new UserManager7VoucherSecretStore(file.Path).Save(id, "synthetic"u8);
        var journal = new UserManager7CreateClaimStore(file.Path);
        using (var lease = journal.TryClaimForQualification(id)) Assert.NotNull(lease);
        if (indeterminate) Assert.True(journal.TryMarkIndeterminate(id));
        var scope = journal.ReadUncertainCreationScope(id);
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = before.OpenRaw()) c.BackupDatabase(copy);
        Assert.False(journal.TryRecordRecoveryObservation(new(scope, null)));
        Assert.Null(journal.ReadRecoveryEvidence(id));
        var review = new UserManager7UncertainCreationReview(scope, new("*1", false));
        Assert.True(journal.TryRecordRecoveryObservation(review));
        Assert.False(journal.TryRecordRecoveryObservation(review));
        Assert.Equal(new UserManager7StoredRecovery(scope.State, "*1"), journal.ReadRecoveryEvidence(id));
        Assert.Equal(scope.State, journal.Read(id));
        Assert.Null(journal.ReadAcknowledgement(id));
        Assert.False(journal.TryRecordAcknowledgement(id, new(UserManager7CreateWireOutcome.Acknowledged, "*1")));
        Assert.Null(journal.TryClaimForQualification(id));
        Assert.Throws<InvalidOperationException>(() => journal.TryRecordRecoveryObservation(new(scope, new("*2", false))));
        if (!indeterminate) Assert.True(journal.TryMarkIndeterminate(id));
        Assert.Equal(new UserManager7StoredRecovery(scope.State, "*1"), journal.ReadRecoveryEvidence(id));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        {
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE um7_recovery_evidence SET RemoteId='*2';"));
            Assert.Throws<SqliteException>(() => Execute(c, "DELETE FROM um7_recovery_evidence;"));
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT OR REPLACE INTO um7_recovery_evidence SELECT * FROM um7_recovery_evidence;"));
            using var copy = identical.OpenRaw();
            c.BackupDatabase(copy);
        }
        UserManager7CreateClaimStore.RequireEquivalentRecoveryForRestore(file.Path, identical.Path);
        Assert.Throws<InvalidOperationException>(() => UserManager7CreateClaimStore.RequireEquivalentRecoveryForRestore(file.Path, before.Path));
        Assert.Throws<InvalidOperationException>(() => UserManager7CreateClaimStore.RequireEquivalentRecoveryForRestore(before.Path, file.Path));
    }

    [Theory]
    [InlineData("invalid-id")]
    [InlineData("false-ack")]
    [InlineData("wrong-scope")]
    [InlineData("drift")]
    [InlineData("state-changed")]
    [InlineData("acknowledged")]
    [SupportedOSPlatform("windows")]
    public void Um7RecoveryEvidenceRejectsUntrustedOrStaleReview(string condition)
    {
        using var file = new TestFile();
        Guid id = SeedUm7SecretIntent(file.Path);
        new UserManager7VoucherSecretStore(file.Path).Save(id, "synthetic"u8);
        var journal = new UserManager7CreateClaimStore(file.Path);
        using (var lease = journal.TryClaimForQualification(id)) Assert.NotNull(lease);
        var scope = journal.ReadUncertainCreationScope(id);
        if (condition == "wrong-scope") scope = scope with { Intent = scope.Intent with { GroupName = "other" } };
        if (condition == "drift")
        {
            using var c = DatabaseStore.OpenExisting(file.Path);
            Execute(c, "UPDATE voucher_reservations SET Username='changed';");
        }
        if (condition == "state-changed") Assert.True(journal.TryMarkIndeterminate(id));
        if (condition == "acknowledged")
            Assert.True(journal.TryRecordAcknowledgement(id, new(UserManager7CreateWireOutcome.Acknowledged, "*1")));
        var review = new UserManager7UncertainCreationReview(scope,
            new(condition == "invalid-id" ? "bad" : "*1", condition == "false-ack"));
        if (condition is "invalid-id" or "false-ack")
            Assert.Throws<ArgumentException>(() => journal.TryRecordRecoveryObservation(review));
        else Assert.Throws<InvalidOperationException>(() => journal.TryRecordRecoveryObservation(review));
        Assert.Null(journal.ReadRecoveryEvidence(id));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Um7RecoveryEvidenceAndAcknowledgementRaceHasExactlyOneWinner()
    {
        using var file = new TestFile();
        Guid id = SeedUm7SecretIntent(file.Path);
        new UserManager7VoucherSecretStore(file.Path).Save(id, "synthetic"u8);
        var journal = new UserManager7CreateClaimStore(file.Path);
        using (var lease = journal.TryClaimForQualification(id)) Assert.NotNull(lease);
        var review = new UserManager7UncertainCreationReview(journal.ReadUncertainCreationScope(id), new("*1", false));
        bool recovered = false, acknowledged = false;
        Parallel.Invoke(
            () =>
            {
                try { recovered = new UserManager7CreateClaimStore(file.Path).TryRecordRecoveryObservation(review); }
                catch (InvalidOperationException) when (journal.ReadAcknowledgement(id) is not null) { }
            },
            () => acknowledged = new UserManager7CreateClaimStore(file.Path)
                .TryRecordAcknowledgement(id, new(UserManager7CreateWireOutcome.Acknowledged, "*2")));
        Assert.NotEqual(recovered, acknowledged);
        Assert.Equal(recovered, journal.ReadRecoveryEvidence(id) is not null);
        Assert.Equal(acknowledged, journal.ReadAcknowledgement(id) is not null);
        Assert.Null(journal.TryClaimForQualification(id));
    }

    [Theory]
    [InlineData("acknowledged")]
    [InlineData("recovered")]
    [InlineData("recovered-indeterminate")]
    [InlineData("receipt-only")]
    [InlineData("claim-only")]
    [InlineData("drift")]
    [SupportedOSPlatform("windows")]
    public void Um7ProfileLinkScopeRequiresPositiveBoundCreationEvidence(string condition)
    {
        using var file = new TestFile();
        Guid id = SeedUm7SecretIntent(file.Path);
        new UserManager7VoucherSecretStore(file.Path).Save(id, "synthetic"u8);
        var journal = new UserManager7CreateClaimStore(file.Path);
        using (var lease = journal.TryClaimForQualification(id)) Assert.NotNull(lease);
        bool recovery = condition is "recovered" or "recovered-indeterminate";
        if (recovery)
        {
            if (condition == "recovered-indeterminate") Assert.True(journal.TryMarkIndeterminate(id));
            Assert.True(journal.TryRecordRecoveryObservation(new(journal.ReadUncertainCreationScope(id), new("*1", false))));
        }
        else if (condition != "claim-only")
        {
            Assert.True(journal.TryRecordAcknowledgement(id, new(UserManager7CreateWireOutcome.Acknowledged, "*1")));
            if (condition != "receipt-only")
                Assert.True(journal.TryRecordDisabledObservation(new(journal.ReadAcknowledgedScope(id), new("*1", true))));
        }
        if (condition == "drift")
        {
            using var c = DatabaseStore.OpenExisting(file.Path);
            Execute(c, "UPDATE voucher_reservations SET Username='changed';");
        }
        if (condition is "receipt-only" or "claim-only" or "drift")
            Assert.Throws<InvalidOperationException>(() => journal.ReadProfileLinkScope(id));
        else
        {
            var scope = journal.ReadProfileLinkScope(id);
            Assert.Equal(id, scope.Intent.ReservationId);
            Assert.Equal("*1", scope.RemoteId);
            Assert.Equal("day", scope.Intent.ProfileName);
            Assert.Equal(recovery, scope.FromRecovery);
            Assert.Equal(condition == "recovered-indeterminate" ? UserManager7CreateClaimState.Indeterminate :
                UserManager7CreateClaimState.DispatchStarted, scope.ClaimState);
            Assert.Equal(scope, journal.ReadProfileLinkScope(id));
            Assert.Null(journal.TryClaimForQualification(id));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SupportedOSPlatform("windows")]
    public void Um7ProfileLinkClaimIsDurableAndCannotBeRearmed(bool recovered)
    {
        using var file = new TestFile();
        using var before = new TestFile();
        using var identical = new TestFile();
        Guid id = SeedUm7LinkScope(file.Path, recovered);
        var scope = new UserManager7CreateClaimStore(file.Path).ReadProfileLinkScope(id);
        var review = ClearUm7LinkReview(scope);
        var journal = new UserManager7ProfileLinkJournal(file.Path);
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = before.OpenRaw()) c.BackupDatabase(copy);
        Assert.True(journal.TryClaimForQualification(review));
        Assert.False(journal.TryClaimForQualification(review));
        Assert.Equal(new UserManager7ProfileLinkClaim("*1", "*2", "*3", UserManager7ProfileLinkClaimState.DispatchStarted),
            new UserManager7ProfileLinkJournal(file.Path).Read(id));
        Assert.True(journal.TryMarkIndeterminate(id));
        Assert.False(journal.TryMarkIndeterminate(id));
        Assert.False(journal.TryClaimForQualification(review));
        Assert.Equal(UserManager7ProfileLinkClaimState.Indeterminate, journal.Read(id)!.State);
        using (var c = DatabaseStore.OpenExisting(file.Path))
        {
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE um7_profile_link_claims SET State=2;"));
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE um7_profile_link_claims SET ProfileRemoteId='*9';"));
            Assert.Throws<SqliteException>(() => Execute(c, "DELETE FROM um7_profile_link_claims;"));
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT OR REPLACE INTO um7_profile_link_claims SELECT ReservationId,AccountRemoteId,ProfileRemoteId,GroupRemoteId,2 FROM um7_profile_link_claims;"));
            using var copy = identical.OpenRaw();
            c.BackupDatabase(copy);
        }
        UserManager7ProfileLinkJournal.RequireEquivalentForRestore(file.Path, identical.Path);
        Assert.Throws<InvalidOperationException>(() => UserManager7ProfileLinkJournal.RequireEquivalentForRestore(file.Path, before.Path));
        Assert.Throws<InvalidOperationException>(() => UserManager7ProfileLinkJournal.RequireEquivalentForRestore(before.Path, file.Path));
    }

    [Theory]
    [InlineData("assignment")]
    [InlineData("unknown-assignments")]
    [InlineData("blocked-state")]
    [InlineData("wrong-profile")]
    [InlineData("wrong-group")]
    [InlineData("bad-id")]
    [InlineData("wrong-scope")]
    [InlineData("drift")]
    [InlineData("assigned-start")]
    [InlineData("unknown-start")]
    [SupportedOSPlatform("windows")]
    public void Um7ProfileLinkClaimRejectsUnqualifiedEvidence(string condition)
    {
        using var file = new TestFile();
        Guid id = SeedUm7LinkScope(file.Path, false);
        var scope = new UserManager7CreateClaimStore(file.Path).ReadProfileLinkScope(id);
        var review = ClearUm7LinkReview(scope);
        var evidence = review.Evidence;
        evidence = condition switch
        {
            "assignment" => evidence with { Assignments = [new("*4", "001", "day", "used", null)] },
            "unknown-assignments" => evidence with { Assignments = null },
            "blocked-state" => evidence with { State = UserManager7ProfileLinkPreflightState.PolicyUnknown },
            "wrong-profile" => evidence with { Profile = evidence.Profile! with { Name = "other" } },
            "wrong-group" => evidence with { Group = evidence.Group! with { Name = "other" } },
            "bad-id" => evidence with { Profile = evidence.Profile! with { RemoteId = "bad" } },
            "assigned-start" => evidence with { Profile = evidence.Profile! with { StartsWhenRaw = "assigned" } },
            "unknown-start" => evidence with { Profile = evidence.Profile! with { StartsWhenRaw = null } },
            _ => evidence
        };
        if (condition == "wrong-scope") scope = scope with { RemoteId = "*9" };
        if (condition == "drift")
        {
            using var c = DatabaseStore.OpenExisting(file.Path);
            Execute(c, "UPDATE voucher_reservations SET Username='changed';");
        }
        var journal = new UserManager7ProfileLinkJournal(file.Path);
        if (condition is "wrong-scope" or "drift")
            Assert.Throws<InvalidOperationException>(() => journal.TryClaimForQualification(new(scope, evidence)));
        else Assert.Throws<ArgumentException>(() => journal.TryClaimForQualification(new(scope, evidence)));
        Assert.Null(journal.Read(id));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Um7ProfileLinkConcurrentClaimsHaveOneWinner()
    {
        using var file = new TestFile();
        Guid id = SeedUm7LinkScope(file.Path, true);
        var review = ClearUm7LinkReview(new UserManager7CreateClaimStore(file.Path).ReadProfileLinkScope(id));
        int winners = 0;
        Parallel.For(0, 8, _ =>
        {
            if (new UserManager7ProfileLinkJournal(file.Path).TryClaimForQualification(review))
                Interlocked.Increment(ref winners);
        });
        Assert.Equal(1, winners);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Um7ProfileLinkSqlGuardRejectsReceiptOnlyAndWrongAccount()
    {
        using var file = new TestFile();
        Guid id = SeedUm7SecretIntent(file.Path);
        new UserManager7VoucherSecretStore(file.Path).Save(id, "synthetic"u8);
        var journal = new UserManager7CreateClaimStore(file.Path);
        using (var lease = journal.TryClaimForQualification(id)) Assert.NotNull(lease);
        Assert.True(journal.TryRecordAcknowledgement(id, new(UserManager7CreateWireOutcome.Acknowledged, "*1")));
        using (var c = DatabaseStore.OpenExisting(file.Path))
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT INTO um7_profile_link_claims SELECT ReservationId,'*1','*2','*3',2 FROM um7_create_claims;"));
        Assert.True(journal.TryRecordDisabledObservation(new(journal.ReadAcknowledgedScope(id), new("*1", true))));
        using (var c = DatabaseStore.OpenExisting(file.Path))
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT INTO um7_profile_link_claims SELECT ReservationId,'*9','*2','*3',2 FROM um7_create_claims;"));
        Assert.Null(new UserManager7ProfileLinkJournal(file.Path).Read(id));
    }

    [SupportedOSPlatform("windows")]
    private static Guid SeedUm7LinkScope(string path, bool recovery)
    {
        Guid id = SeedUm7SecretIntent(path);
        new UserManager7VoucherSecretStore(path).Save(id, "synthetic"u8);
        var journal = new UserManager7CreateClaimStore(path);
        using (var lease = journal.TryClaimForQualification(id)) Assert.NotNull(lease);
        if (recovery)
        {
            Assert.True(journal.TryMarkIndeterminate(id));
            Assert.True(journal.TryRecordRecoveryObservation(new(journal.ReadUncertainCreationScope(id), new("*1", false))));
        }
        else
        {
            Assert.True(journal.TryRecordAcknowledgement(id, new(UserManager7CreateWireOutcome.Acknowledged, "*1")));
            Assert.True(journal.TryRecordDisabledObservation(new(journal.ReadAcknowledgedScope(id), new("*1", true))));
        }
        return id;
    }

    private static UserManager7ProfileLinkReview ClearUm7LinkReview(UserManager7ProfileLinkScope scope) =>
        new(scope, new(UserManager7ProfileLinkPreflightState.NoVisibleConflict,
            new("*2", "day", null, "first-auth", null), new("*3", "voucher"), []));

    [Theory]
    [InlineData(null)]
    [InlineData("*4")]
    [SupportedOSPlatform("windows")]
    public void Um7LinkAcknowledgementIsImmutableAndRestoreCannotLoseIt(string? remote)
    {
        using var file = new TestFile();
        using var before = new TestFile();
        using var identical = new TestFile();
        Guid id = SeedUm7LinkScope(file.Path, false);
        var scope = new UserManager7CreateClaimStore(file.Path).ReadProfileLinkScope(id);
        var review = ClearUm7LinkReview(scope);
        var journal = new UserManager7ProfileLinkJournal(file.Path);
        Assert.True(journal.TryClaimForQualification(review));
        var claim = journal.Read(id)!;
        Assert.Null(journal.ReadAcknowledgement(id));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = before.OpenRaw()) c.BackupDatabase(copy);
        var receipt = new UserManager7ProfileLinkWireReceipt(UserManager7ProfileLinkWireOutcome.Acknowledged, remote);
        Assert.True(journal.TryRecordAcknowledgement(scope, claim, receipt));
        Assert.False(journal.TryRecordAcknowledgement(scope, claim, receipt));
        Assert.Throws<InvalidOperationException>(() => journal.TryRecordAcknowledgement(scope, claim,
            new(UserManager7ProfileLinkWireOutcome.Acknowledged, "*9")));
        Assert.Equal(new UserManager7ProfileLinkAcknowledgement(remote),
            new UserManager7ProfileLinkJournal(file.Path).ReadAcknowledgement(id));
        Assert.Equal(claim, journal.Read(id));
        Assert.False(journal.TryMarkIndeterminate(id));
        Assert.False(journal.TryClaimForQualification(review));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        {
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE um7_profile_link_acknowledgements SET RemoteId='*9';"));
            Assert.Throws<SqliteException>(() => Execute(c, "DELETE FROM um7_profile_link_acknowledgements;"));
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT OR REPLACE INTO um7_profile_link_acknowledgements SELECT ReservationId,'*9' FROM um7_profile_link_acknowledgements;"));
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE um7_profile_link_claims SET State=3;"));
            using var copy = identical.OpenRaw();
            c.BackupDatabase(copy);
        }
        UserManager7ProfileLinkJournal.RequireEquivalentAcknowledgementsForRestore(file.Path, identical.Path);
        Assert.Throws<InvalidOperationException>(() => UserManager7ProfileLinkJournal.RequireEquivalentAcknowledgementsForRestore(file.Path, before.Path));
        Assert.Throws<InvalidOperationException>(() => UserManager7ProfileLinkJournal.RequireEquivalentAcknowledgementsForRestore(before.Path, file.Path));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("*4")]
    [SupportedOSPlatform("windows")]
    public void Um7AcknowledgedLinkScopeRequiresReceiptAndPreservesExactIdentity(string? returned)
    {
        using var file = new TestFile();
        Guid id = SeedUm7LinkScope(file.Path, false);
        var scope = new UserManager7CreateClaimStore(file.Path).ReadProfileLinkScope(id);
        var journal = new UserManager7ProfileLinkJournal(file.Path);
        Assert.Throws<InvalidOperationException>(() => journal.ReadAcknowledgedLinkScope(id));
        Assert.True(journal.TryClaimForQualification(ClearUm7LinkReview(scope)));
        Assert.Throws<InvalidOperationException>(() => journal.ReadAcknowledgedLinkScope(id));
        var claim = journal.Read(id)!;
        Assert.True(journal.TryRecordAcknowledgement(scope, claim,
            new(UserManager7ProfileLinkWireOutcome.Acknowledged, returned)));
        Assert.Equal(new UserManager7AcknowledgedLinkScope(scope, claim, new(returned)),
            journal.ReadAcknowledgedLinkScope(id));
        using var c = DatabaseStore.OpenExisting(file.Path);
        Execute(c, "UPDATE voucher_reservations SET Username='changed';");
        Assert.Throws<InvalidOperationException>(() => journal.ReadAcknowledgedLinkScope(id));
    }

    [Theory]
    [InlineData("no-claim")]
    [InlineData("indeterminate")]
    [InlineData("bad-receipt")]
    [InlineData("bad-id")]
    [InlineData("wrong-profile")]
    [InlineData("drift")]
    [SupportedOSPlatform("windows")]
    public void Um7LinkAcknowledgementRejectsUnsafeEvidence(string condition)
    {
        using var file = new TestFile();
        Guid id = SeedUm7LinkScope(file.Path, true);
        var scope = new UserManager7CreateClaimStore(file.Path).ReadProfileLinkScope(id);
        var journal = new UserManager7ProfileLinkJournal(file.Path);
        if (condition != "no-claim") Assert.True(journal.TryClaimForQualification(ClearUm7LinkReview(scope)));
        var claim = new UserManager7ProfileLinkClaim("*1", condition == "wrong-profile" ? "*9" : "*2",
            "*3", UserManager7ProfileLinkClaimState.DispatchStarted);
        if (condition == "indeterminate") Assert.True(journal.TryMarkIndeterminate(id));
        if (condition == "drift")
        {
            using var c = DatabaseStore.OpenExisting(file.Path);
            Execute(c, "UPDATE voucher_reservations SET Username='changed';");
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT INTO um7_profile_link_acknowledgements SELECT ReservationId,'*4' FROM um7_profile_link_claims;"));
        }
        var receipt = new UserManager7ProfileLinkWireReceipt(
            condition == "bad-receipt" ? UserManager7ProfileLinkWireOutcome.Indeterminate : UserManager7ProfileLinkWireOutcome.Acknowledged,
            condition == "bad-id" ? "bad" : "*4");
        if (condition is "bad-receipt" or "bad-id")
            Assert.Throws<ArgumentException>(() => journal.TryRecordAcknowledgement(scope, claim, receipt));
        else if (condition is "wrong-profile" or "drift")
            Assert.Throws<InvalidOperationException>(() => journal.TryRecordAcknowledgement(scope, claim, receipt));
        else Assert.False(journal.TryRecordAcknowledgement(scope, claim, receipt));
        Assert.Null(journal.ReadAcknowledgement(id));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Um7LinkAcknowledgementAndIndeterminateRaceHaveOneWinner()
    {
        using var file = new TestFile();
        Guid id = SeedUm7LinkScope(file.Path, true);
        var scope = new UserManager7CreateClaimStore(file.Path).ReadProfileLinkScope(id);
        var journal = new UserManager7ProfileLinkJournal(file.Path);
        Assert.True(journal.TryClaimForQualification(ClearUm7LinkReview(scope)));
        var claim = journal.Read(id)!;
        bool acknowledged = false, indeterminate = false;
        Parallel.Invoke(
            () => acknowledged = new UserManager7ProfileLinkJournal(file.Path).TryRecordAcknowledgement(scope, claim,
                new(UserManager7ProfileLinkWireOutcome.Acknowledged, "*4")),
            () => indeterminate = new UserManager7ProfileLinkJournal(file.Path).TryMarkIndeterminate(id));
        Assert.NotEqual(acknowledged, indeterminate);
        Assert.Equal(acknowledged, journal.ReadAcknowledgement(id) is not null);
        Assert.Equal(indeterminate ? UserManager7ProfileLinkClaimState.Indeterminate :
            UserManager7ProfileLinkClaimState.DispatchStarted, journal.Read(id)!.State);
        Assert.False(journal.TryClaimForQualification(ClearUm7LinkReview(scope)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("*4")]
    [SupportedOSPlatform("windows")]
    public void Um7LinkObservationIsImmutableAndRestoreCannotLoseIt(string? returned)
    {
        using var file = new TestFile();
        using var before = new TestFile();
        using var same = new TestFile();
        Guid id = SeedUm7LinkScope(file.Path, false);
        var journal = new UserManager7ProfileLinkJournal(file.Path);
        var creation = new UserManager7CreateClaimStore(file.Path).ReadProfileLinkScope(id);
        Assert.True(journal.TryClaimForQualification(ClearUm7LinkReview(creation)));
        Assert.True(journal.TryRecordAcknowledgement(creation, journal.Read(id)!,
            new(UserManager7ProfileLinkWireOutcome.Acknowledged, returned)));
        var scope = journal.ReadAcknowledgedLinkScope(id);
        Assert.False(journal.TryRecordLinkObservation(new(scope, null)));
        Assert.Null(journal.ReadLinkObservationId(id));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = before.OpenRaw()) c.BackupDatabase(copy);
        var row = new UserManager7Assignment("*4", scope.Creation.Intent.Username,
            scope.Creation.Intent.ProfileName, "running", null);
        Assert.True(journal.TryRecordLinkObservation(new(scope, row)));
        Assert.False(journal.TryRecordLinkObservation(new(scope, row with { StateRaw = "used" })));
        Assert.Equal("*4", new UserManager7ProfileLinkJournal(file.Path).ReadLinkObservationId(id));
        Assert.False(journal.TryClaimForQualification(ClearUm7LinkReview(creation)));
        if (returned is null)
            Assert.Throws<InvalidOperationException>(() => journal.TryRecordLinkObservation(new(scope, row with { RemoteId = "*5" })));
        else
            Assert.Throws<ArgumentException>(() => journal.TryRecordLinkObservation(new(scope, row with { RemoteId = "*5" })));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        {
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE um7_profile_link_observations SET RemoteId='*9';"));
            Assert.Throws<SqliteException>(() => Execute(c, "DELETE FROM um7_profile_link_observations;"));
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT OR REPLACE INTO um7_profile_link_observations SELECT ReservationId,'*9' FROM um7_profile_link_observations;"));
            using var copy = same.OpenRaw();
            c.BackupDatabase(copy);
        }
        UserManager7ProfileLinkJournal.RequireEquivalentLinkObservationsForRestore(file.Path, same.Path);
        Assert.Throws<InvalidOperationException>(() => UserManager7ProfileLinkJournal.RequireEquivalentLinkObservationsForRestore(file.Path, before.Path));
        Assert.Throws<InvalidOperationException>(() => UserManager7ProfileLinkJournal.RequireEquivalentLinkObservationsForRestore(before.Path, file.Path));
    }

    [Theory]
    [InlineData("username")]
    [InlineData("profile")]
    [InlineData("malformed")]
    [InlineData("receipt-mismatch")]
    [InlineData("scope-drift")]
    [SupportedOSPlatform("windows")]
    public void Um7LinkObservationRejectsUnsafeEvidence(string condition)
    {
        using var file = new TestFile();
        Guid id = SeedUm7LinkScope(file.Path, true);
        var journal = new UserManager7ProfileLinkJournal(file.Path);
        var creation = new UserManager7CreateClaimStore(file.Path).ReadProfileLinkScope(id);
        Assert.True(journal.TryClaimForQualification(ClearUm7LinkReview(creation)));
        Assert.True(journal.TryRecordAcknowledgement(creation, journal.Read(id)!,
            new(UserManager7ProfileLinkWireOutcome.Acknowledged, "*4")));
        var scope = journal.ReadAcknowledgedLinkScope(id);
        var row = new UserManager7Assignment(
            condition == "malformed" ? "invalid" : condition == "receipt-mismatch" ? "*9" : "*4",
            condition == "username" ? "other" : creation.Intent.Username,
            condition == "profile" ? "other" : creation.Intent.ProfileName, null, null);
        if (condition == "scope-drift")
        {
            using var c = DatabaseStore.OpenExisting(file.Path);
            Execute(c, "UPDATE voucher_reservations SET Username='changed';");
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT INTO um7_profile_link_observations SELECT ReservationId,'*4' FROM um7_profile_link_claims;"));
            Assert.Throws<InvalidOperationException>(() => journal.TryRecordLinkObservation(new(scope, row)));
        }
        else Assert.Throws<ArgumentException>(() => journal.TryRecordLinkObservation(new(scope, row)));
        Assert.Null(journal.ReadLinkObservationId(id));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Um7LinkObservationRequiresReceiptAndMigrationDoesNotFabricateEvidence()
    {
        using var file = new TestFile();
        Guid id = SeedUm7LinkScope(file.Path, false);
        var journal = new UserManager7ProfileLinkJournal(file.Path);
        var creation = new UserManager7CreateClaimStore(file.Path).ReadProfileLinkScope(id);
        Assert.True(journal.TryClaimForQualification(ClearUm7LinkReview(creation)));
        var claim = journal.Read(id)!;
        using (var c = DatabaseStore.OpenExisting(file.Path))
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT INTO um7_profile_link_observations SELECT ReservationId,'*4' FROM um7_profile_link_claims;"));
        Assert.True(journal.TryRecordAcknowledgement(creation, claim,
            new(UserManager7ProfileLinkWireOutcome.Acknowledged, "*4")));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        {
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT INTO um7_profile_link_observations SELECT ReservationId,'*9' FROM um7_profile_link_claims;"));
            RecreateLegacyFixture(c, 19);
        }
        using (var c = DatabaseStore.OpenExisting(file.Path))
            Assert.Equal((long)DatabaseStore.CurrentSchemaVersion, Scalar(c, "PRAGMA user_version;"));
        Assert.Equal(new UserManager7AcknowledgedLinkScope(creation, claim, new("*4")), journal.ReadAcknowledgedLinkScope(id));
        Assert.Null(journal.ReadLinkObservationId(id));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Um7LinkObservationConcurrentIdenticalEvidenceHasOneInsert()
    {
        using var file = new TestFile();
        Guid id = SeedUm7LinkScope(file.Path, true);
        var journal = new UserManager7ProfileLinkJournal(file.Path);
        var creation = new UserManager7CreateClaimStore(file.Path).ReadProfileLinkScope(id);
        Assert.True(journal.TryClaimForQualification(ClearUm7LinkReview(creation)));
        Assert.True(journal.TryRecordAcknowledgement(creation, journal.Read(id)!,
            new(UserManager7ProfileLinkWireOutcome.Acknowledged, null)));
        var scope = journal.ReadAcknowledgedLinkScope(id);
        var evidence = new UserManager7LinkReadbackEvidence(scope,
            new("*4", creation.Intent.Username, creation.Intent.ProfileName, null, null));
        bool first = false, second = false;
        Parallel.Invoke(
            () => first = new UserManager7ProfileLinkJournal(file.Path).TryRecordLinkObservation(evidence),
            () => second = new UserManager7ProfileLinkJournal(file.Path).TryRecordLinkObservation(evidence));
        Assert.NotEqual(first, second);
        Assert.Equal("*4", journal.ReadLinkObservationId(id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SupportedOSPlatform("windows")]
    public void Um7UncertainLinkScopeRetainsClaimWithoutInventingReceipt(bool indeterminate)
    {
        using var file = new TestFile();
        Guid id = SeedUm7LinkScope(file.Path, false);
        var journal = new UserManager7ProfileLinkJournal(file.Path);
        var creation = new UserManager7CreateClaimStore(file.Path).ReadProfileLinkScope(id);
        Assert.Throws<InvalidOperationException>(() => journal.ReadUncertainLinkScope(id));
        Assert.True(journal.TryClaimForQualification(ClearUm7LinkReview(creation)));
        if (indeterminate) Assert.True(journal.TryMarkIndeterminate(id));
        var claim = journal.Read(id)!;
        var scope = journal.ReadUncertainLinkScope(id);
        Assert.Equal(new UserManager7UncertainLinkScope(creation, claim), scope);
        Assert.Equal(indeterminate ? UserManager7ProfileLinkClaimState.Indeterminate :
            UserManager7ProfileLinkClaimState.DispatchStarted, scope.Claim.State);
        Assert.Null(journal.ReadAcknowledgement(id));
        Assert.Null(journal.ReadLinkObservationId(id));
        Assert.False(journal.TryClaimForQualification(ClearUm7LinkReview(creation)));
        using var c = DatabaseStore.OpenExisting(file.Path);
        Execute(c, "UPDATE voucher_reservations SET Username='changed';");
        Assert.Throws<InvalidOperationException>(() => journal.ReadUncertainLinkScope(id));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("*4")]
    [SupportedOSPlatform("windows")]
    public void Um7UncertainLinkScopeRejectsAnyRetainedReceipt(string? returned)
    {
        using var file = new TestFile();
        Guid id = SeedUm7LinkScope(file.Path, true);
        var journal = new UserManager7ProfileLinkJournal(file.Path);
        var creation = new UserManager7CreateClaimStore(file.Path).ReadProfileLinkScope(id);
        Assert.True(journal.TryClaimForQualification(ClearUm7LinkReview(creation)));
        var scope = journal.ReadUncertainLinkScope(id);
        Assert.True(journal.TryRecordAcknowledgement(creation, scope.Claim,
            new(UserManager7ProfileLinkWireOutcome.Acknowledged, returned)));
        Assert.Throws<InvalidOperationException>(() => journal.ReadUncertainLinkScope(id));
        Assert.Equal(new UserManager7ProfileLinkAcknowledgement(returned), journal.ReadAcknowledgement(id));
        Assert.Null(journal.ReadLinkObservationId(id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SupportedOSPlatform("windows")]
    public void Um7LinkRecoveryIsImmutableAndRestoreCannotLoseIt(bool indeterminate)
    {
        using var file = new TestFile();
        using var before = new TestFile();
        using var same = new TestFile();
        Guid id = SeedUm7LinkScope(file.Path, indeterminate);
        var journal = new UserManager7ProfileLinkJournal(file.Path);
        var creation = new UserManager7CreateClaimStore(file.Path).ReadProfileLinkScope(id);
        Assert.True(journal.TryClaimForQualification(ClearUm7LinkReview(creation)));
        if (indeterminate) Assert.True(journal.TryMarkIndeterminate(id));
        var scope = journal.ReadUncertainLinkScope(id);
        Assert.False(journal.TryRecordLinkRecovery(new(scope, null)));
        Assert.Null(journal.ReadLinkRecovery(id));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = before.OpenRaw()) c.BackupDatabase(copy);
        var row = new UserManager7Assignment("*4", creation.Intent.Username, creation.Intent.ProfileName, null, null);
        Assert.True(journal.TryRecordLinkRecovery(new(scope, row)));
        Assert.False(journal.TryRecordLinkRecovery(new(scope, row with { StateRaw = "used" })));
        Assert.Throws<InvalidOperationException>(() => journal.TryRecordLinkRecovery(new(scope, row with { RemoteId = "*5" })));
        Assert.Equal(new UserManager7StoredLinkRecovery(scope.Claim.State, "*4"), journal.ReadLinkRecovery(id));
        Assert.Null(journal.ReadAcknowledgement(id));
        Assert.Null(journal.ReadLinkObservationId(id));
        Assert.False(journal.TryClaimForQualification(ClearUm7LinkReview(creation)));
        if (!indeterminate)
        {
            Assert.Throws<InvalidOperationException>(() => journal.TryRecordAcknowledgement(creation, scope.Claim,
                new(UserManager7ProfileLinkWireOutcome.Acknowledged, "*4")));
            Assert.True(journal.TryMarkIndeterminate(id));
            Assert.Equal(new UserManager7StoredLinkRecovery(scope.Claim.State, "*4"), journal.ReadLinkRecovery(id));
            Assert.False(journal.TryRecordLinkRecovery(new(journal.ReadUncertainLinkScope(id), row)));
        }
        using (var c = DatabaseStore.OpenExisting(file.Path))
        {
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE um7_profile_link_recovery SET RemoteId='*9';"));
            Assert.Throws<SqliteException>(() => Execute(c, "DELETE FROM um7_profile_link_recovery;"));
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT OR REPLACE INTO um7_profile_link_recovery SELECT ReservationId,StateAtObservation,'*9' FROM um7_profile_link_recovery;"));
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT INTO um7_profile_link_acknowledgements SELECT ReservationId,'*4' FROM um7_profile_link_claims;"));
            using var copy = same.OpenRaw();
            c.BackupDatabase(copy);
        }
        UserManager7ProfileLinkJournal.RequireEquivalentLinkRecoveryForRestore(file.Path, same.Path);
        Assert.Throws<InvalidOperationException>(() => UserManager7ProfileLinkJournal.RequireEquivalentLinkRecoveryForRestore(file.Path, before.Path));
        Assert.Throws<InvalidOperationException>(() => UserManager7ProfileLinkJournal.RequireEquivalentLinkRecoveryForRestore(before.Path, file.Path));
    }

    [Theory]
    [InlineData("username")]
    [InlineData("profile")]
    [InlineData("malformed")]
    [InlineData("scope-drift")]
    [InlineData("late-receipt")]
    [SupportedOSPlatform("windows")]
    public void Um7LinkRecoveryRejectsUnsafeObservation(string condition)
    {
        using var file = new TestFile();
        Guid id = SeedUm7LinkScope(file.Path, false);
        var journal = new UserManager7ProfileLinkJournal(file.Path);
        var creation = new UserManager7CreateClaimStore(file.Path).ReadProfileLinkScope(id);
        Assert.True(journal.TryClaimForQualification(ClearUm7LinkReview(creation)));
        var scope = journal.ReadUncertainLinkScope(id);
        var row = new UserManager7Assignment(condition == "malformed" ? "invalid" : "*4",
            condition == "username" ? "other" : creation.Intent.Username,
            condition == "profile" ? "other" : creation.Intent.ProfileName, null, null);
        if (condition == "scope-drift")
        {
            using var c = DatabaseStore.OpenExisting(file.Path);
            Execute(c, "UPDATE voucher_reservations SET Username='changed';");
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT INTO um7_profile_link_recovery SELECT ReservationId,State,'*4' FROM um7_profile_link_claims;"));
            Assert.Throws<InvalidOperationException>(() => journal.TryRecordLinkRecovery(new(scope, row)));
        }
        else if (condition == "late-receipt")
        {
            Assert.True(journal.TryRecordAcknowledgement(creation, scope.Claim,
                new(UserManager7ProfileLinkWireOutcome.Acknowledged, null)));
            Assert.Throws<InvalidOperationException>(() => journal.TryRecordLinkRecovery(new(scope, row)));
            using var c = DatabaseStore.OpenExisting(file.Path);
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT INTO um7_profile_link_recovery SELECT ReservationId,State,'*4' FROM um7_profile_link_claims;"));
        }
        else Assert.Throws<ArgumentException>(() => journal.TryRecordLinkRecovery(new(scope, row)));
        Assert.Null(journal.ReadLinkRecovery(id));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Um7LinkRecoveryAndReceiptRaceHasExactlyOneWinner()
    {
        using var file = new TestFile();
        Guid id = SeedUm7LinkScope(file.Path, true);
        var journal = new UserManager7ProfileLinkJournal(file.Path);
        var creation = new UserManager7CreateClaimStore(file.Path).ReadProfileLinkScope(id);
        Assert.True(journal.TryClaimForQualification(ClearUm7LinkReview(creation)));
        var scope = journal.ReadUncertainLinkScope(id);
        var review = new UserManager7UncertainLinkReview(scope,
            new("*4", creation.Intent.Username, creation.Intent.ProfileName, null, null));
        bool recovery = false, receipt = false;
        Parallel.Invoke(
            () => { try { recovery = new UserManager7ProfileLinkJournal(file.Path).TryRecordLinkRecovery(review); }
                catch (InvalidOperationException) { } },
            () => { try { receipt = new UserManager7ProfileLinkJournal(file.Path).TryRecordAcknowledgement(creation, scope.Claim,
                new(UserManager7ProfileLinkWireOutcome.Acknowledged, "*4")); }
                catch (InvalidOperationException) { } });
        Assert.NotEqual(recovery, receipt);
        Assert.Equal(recovery, journal.ReadLinkRecovery(id) is not null);
        Assert.Equal(receipt, journal.ReadAcknowledgement(id) is not null);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Um7LinkRecoveryMigrationDoesNotFabricateEvidence()
    {
        using var file = new TestFile();
        Guid id = SeedUm7LinkScope(file.Path, false);
        var journal = new UserManager7ProfileLinkJournal(file.Path);
        var creation = new UserManager7CreateClaimStore(file.Path).ReadProfileLinkScope(id);
        Assert.True(journal.TryClaimForQualification(ClearUm7LinkReview(creation)));
        var scope = journal.ReadUncertainLinkScope(id);
        using (var c = DatabaseStore.OpenExisting(file.Path))
        {
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT INTO um7_profile_link_recovery SELECT ReservationId,3,'*4' FROM um7_profile_link_claims;"));
            RecreateLegacyFixture(c, 20);
        }
        using (var c = DatabaseStore.OpenExisting(file.Path))
            Assert.Equal((long)DatabaseStore.CurrentSchemaVersion, Scalar(c, "PRAGMA user_version;"));
        Assert.Equal(scope, journal.ReadUncertainLinkScope(id));
        Assert.Null(journal.ReadLinkRecovery(id));
    }

    [Theory]
    [InlineData("bare")]
    [InlineData("receipt")]
    [InlineData("recovered-started")]
    [InlineData("recovered-indeterminate")]
    [SupportedOSPlatform("windows")]
    public void Um7PositiveLinkScopeRequiresAndPreservesExactEvidence(string mode)
    {
        using var file = new TestFile();
        bool recovered = mode.StartsWith("recovered-", StringComparison.Ordinal);
        Guid id = SeedUm7LinkScope(file.Path, recovered);
        var journal = new UserManager7ProfileLinkJournal(file.Path);
        var creation = new UserManager7CreateClaimStore(file.Path).ReadProfileLinkScope(id);
        Assert.Throws<InvalidOperationException>(() => journal.ReadPositiveLinkScope(id));
        Assert.True(journal.TryClaimForQualification(ClearUm7LinkReview(creation)));
        Assert.Throws<InvalidOperationException>(() => journal.ReadPositiveLinkScope(id));
        var row = new UserManager7Assignment("*4", creation.Intent.Username, creation.Intent.ProfileName, null, null);
        if (recovered)
        {
            if (mode == "recovered-indeterminate") Assert.True(journal.TryMarkIndeterminate(id));
            var uncertain = journal.ReadUncertainLinkScope(id);
            Assert.False(journal.TryRecordLinkRecovery(new(uncertain, null)));
            Assert.Throws<InvalidOperationException>(() => journal.ReadPositiveLinkScope(id));
            Assert.True(journal.TryRecordLinkRecovery(new(uncertain, row)));
            Assert.Equal(new UserManager7PositiveLinkScope(creation, uncertain.Claim, "*4", null,
                new(uncertain.Claim.State, "*4")), journal.ReadPositiveLinkScope(id));
            if (mode == "recovered-started")
            {
                Assert.True(journal.TryMarkIndeterminate(id));
                var updated = journal.ReadPositiveLinkScope(id);
                Assert.Equal(UserManager7ProfileLinkClaimState.Indeterminate, updated.Claim.State);
                Assert.Equal(UserManager7ProfileLinkClaimState.DispatchStarted, updated.Recovery!.StateAtObservation);
            }
        }
        else
        {
            var claim = journal.Read(id)!;
            string? returned = mode == "bare" ? null : "*4";
            Assert.True(journal.TryRecordAcknowledgement(creation, claim,
                new(UserManager7ProfileLinkWireOutcome.Acknowledged, returned)));
            Assert.Throws<InvalidOperationException>(() => journal.ReadPositiveLinkScope(id));
            Assert.True(journal.TryRecordLinkObservation(new(journal.ReadAcknowledgedLinkScope(id), row)));
            Assert.Equal(new UserManager7PositiveLinkScope(creation, claim, "*4", new(returned), null),
                journal.ReadPositiveLinkScope(id));
        }
        using var c = DatabaseStore.OpenExisting(file.Path);
        Execute(c, "UPDATE voucher_reservations SET Username='changed';");
        Assert.Throws<InvalidOperationException>(() => journal.ReadPositiveLinkScope(id));
    }

    private static UserManager7ExpectedPolicy ExpectedUm7Policy(string path)
    {
        // Registration needs only the local plan and enrolled target, not DPAPI or a link claim.
        Guid id = SeedUm7SecretIntent(path);
        var intent = new UserManager7CreateIntentStore(path).Read(id)!;
        return new(intent.PlanId, intent.BackendId, intent.RouterId, intent.PlanName,
            intent.LeafSha256, intent.GroupName, "*3",
            new(new("*2", intent.ProfileName, "1d", "first-auth", "1"),
                [new("*5", intent.ProfileName, "base", null, null, null)],
                [new("*7", "base", "0", null, "100", "1h", "1000", "2000", null, null)]));
    }

    [Fact]
    public void Um7ExpectedPolicyRegistrationIsImmutableAndRestoreCannotLoseIt()
    {
        using var file = new TestFile();
        using var before = new TestFile();
        using var same = new TestFile();
        var expected = ExpectedUm7Policy(file.Path);
        var store = new UserManager7ExpectedPolicyStore(file.Path);
        Assert.Null(store.Read(expected.PlanId));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = before.OpenRaw()) c.BackupDatabase(copy);
        Assert.True(store.Register(expected));
        Assert.False(store.Register(expected));
        var retained = new UserManager7ExpectedPolicyStore(file.Path).Read(expected.PlanId);
        Assert.NotNull(retained);
        Assert.True(UserManager7ExpectedPolicyStore.Same(expected, retained));
        Assert.Equal("0", retained.Policy.Limitations[0].DownloadLimitRaw);
        Assert.Null(retained.Policy.Limitations[0].UploadLimitRaw);
        Assert.Throws<InvalidOperationException>(() => store.Register(expected with
            { Policy = expected.Policy with { Profile = expected.Policy.Profile with { ValidityRaw = "2d" } } }));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        {
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE um7_expected_policies SET PolicyJson='{}';"));
            Assert.Throws<SqliteException>(() => Execute(c, "DELETE FROM um7_expected_policies;"));
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT OR REPLACE INTO um7_expected_policies SELECT * FROM um7_expected_policies;"));
            using var copy = same.OpenRaw();
            c.BackupDatabase(copy);
        }
        UserManager7ExpectedPolicyStore.RequireEquivalentForRestore(file.Path, same.Path);
        Assert.Throws<InvalidOperationException>(() => UserManager7ExpectedPolicyStore.RequireEquivalentForRestore(file.Path, before.Path));
        Assert.Throws<InvalidOperationException>(() => UserManager7ExpectedPolicyStore.RequireEquivalentForRestore(before.Path, file.Path));
    }

    [Theory]
    [InlineData("plan")]
    [InlineData("backend")]
    [InlineData("router")]
    [InlineData("name")]
    [InlineData("pin")]
    public void Um7ExpectedPolicyRegistrationRejectsWrongLocalScope(string field)
    {
        using var file = new TestFile();
        var expected = ExpectedUm7Policy(file.Path);
        var store = new UserManager7ExpectedPolicyStore(file.Path);
        var wrong = field switch
        {
            "plan" => expected with { PlanId = Guid.NewGuid() },
            "backend" => expected with { BackendId = Guid.NewGuid() },
            "router" => expected with { RouterId = Guid.NewGuid() },
            "name" => expected with { PlanName = "other" },
            _ => expected with { LeafSha256 = new string('B', 64) }
        };
        Assert.Throws<SqliteException>(() => store.Register(wrong));
        Assert.Null(store.Read(expected.PlanId));
    }

    [Fact]
    public void Um7ExpectedPolicyMigrationDoesNotAutoEnrollAndStalePlanIsRejected()
    {
        using var file = new TestFile();
        var expected = ExpectedUm7Policy(file.Path);
        using (var c = DatabaseStore.OpenExisting(file.Path)) RecreateLegacyFixture(c, 21);
        using (var c = DatabaseStore.OpenExisting(file.Path))
            Assert.Equal((long)DatabaseStore.CurrentSchemaVersion, Scalar(c, "PRAGMA user_version;"));
        var store = new UserManager7ExpectedPolicyStore(file.Path);
        Assert.Null(store.Read(expected.PlanId));
        Assert.True(store.Register(expected));
        using (var c = DatabaseStore.OpenExisting(file.Path))
            Execute(c, "UPDATE plans SET Name='changed';");
        Assert.Throws<InvalidOperationException>(() => store.Read(expected.PlanId));
        Assert.Throws<InvalidOperationException>(() => store.Register(expected));
    }

    [Fact]
    public void Um7ExpectedPolicyConcurrentRegistrationHasOneWinner()
    {
        using var file = new TestFile();
        var expected = ExpectedUm7Policy(file.Path);
        bool first = false, second = false;
        Parallel.Invoke(
            () => first = new UserManager7ExpectedPolicyStore(file.Path).Register(expected),
            () => second = new UserManager7ExpectedPolicyStore(file.Path).Register(expected));
        Assert.NotEqual(first, second);
        Assert.True(UserManager7ExpectedPolicyStore.Same(expected,
            new UserManager7ExpectedPolicyStore(file.Path).Read(expected.PlanId)!));
    }

    [Fact]
    public void Um7ExpectedPolicyRegistrationDoesNotRequireCreationOrLinkClaims()
    {
        using var file = new TestFile();
        var expected = ExpectedUm7Policy(file.Path);
        Assert.True(new UserManager7ExpectedPolicyStore(file.Path).Register(expected));
        using var c = DatabaseStore.OpenExisting(file.Path);
        Assert.Equal(0L, Scalar(c, "SELECT COUNT(*) FROM um7_voucher_secrets;"));
        Assert.Equal(0L, Scalar(c, "SELECT COUNT(*) FROM um7_create_claims;"));
        Assert.Equal(0L, Scalar(c, "SELECT COUNT(*) FROM um7_profile_link_claims;"));
        Assert.Equal(1L, Scalar(c, "SELECT COUNT(*) FROM um7_expected_policies;"));
    }

    private static UserManager7GroupPolicy ExpectedUm7Group(UserManager7ExpectedPolicy plan) =>
        new(plan.GroupRemoteId, plan.GroupName, "chap", "", "Framed-Pool:lab");

    [Fact]
    public void Um7ExpectedGroupRegistrationIsImmutableAndRestoreCannotLoseIt()
    {
        using var file = new TestFile();
        using var before = new TestFile();
        using var same = new TestFile();
        var plan = ExpectedUm7Policy(file.Path);
        var group = ExpectedUm7Group(plan);
        var store = new UserManager7ExpectedGroupPolicyStore(file.Path);
        Assert.Throws<InvalidOperationException>(() => store.Register(plan.PlanId, group));
        Assert.True(new UserManager7ExpectedPolicyStore(file.Path).Register(plan));
        Assert.Null(store.Read(plan.PlanId));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = before.OpenRaw()) c.BackupDatabase(copy);
        Assert.True(store.Register(plan.PlanId, group));
        Assert.False(store.Register(plan.PlanId, group));
        Assert.Equal(group, store.Read(plan.PlanId));
        Assert.Throws<InvalidOperationException>(() => store.Register(plan.PlanId, group with { OuterAuthsRaw = "pap" }));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        {
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE um7_expected_group_policies SET OuterAuths='pap';"));
            Assert.Throws<SqliteException>(() => Execute(c, "DELETE FROM um7_expected_group_policies;"));
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT OR REPLACE INTO um7_expected_group_policies SELECT * FROM um7_expected_group_policies;"));
            using var copy = same.OpenRaw();
            c.BackupDatabase(copy);
        }
        UserManager7ExpectedGroupPolicyStore.RequireEquivalentForRestore(file.Path, same.Path);
        Assert.Throws<InvalidOperationException>(() => UserManager7ExpectedGroupPolicyStore.RequireEquivalentForRestore(file.Path, before.Path));
        Assert.Throws<InvalidOperationException>(() => UserManager7ExpectedGroupPolicyStore.RequireEquivalentForRestore(before.Path, file.Path));
    }

    [Theory]
    [InlineData("id")]
    [InlineData("name")]
    [InlineData("empty-outer")]
    [InlineData("control")]
    [InlineData("oversize")]
    [InlineData("missing-inner")]
    public void Um7ExpectedGroupRegistrationRejectsUnsafeBaseline(string field)
    {
        using var file = new TestFile();
        var plan = ExpectedUm7Policy(file.Path);
        Assert.True(new UserManager7ExpectedPolicyStore(file.Path).Register(plan));
        var group = ExpectedUm7Group(plan);
        var store = new UserManager7ExpectedGroupPolicyStore(file.Path);
        var wrong = field switch
        {
            "id" => group with { RemoteId = "*9" },
            "name" => group with { Name = "other" },
            "empty-outer" => group with { OuterAuthsRaw = "" },
            "control" => group with { AttributesRaw = "x\n" },
            "oversize" => group with { InnerAuthsRaw = new string('é', 257) },
            _ => group with { InnerAuthsRaw = null! }
        };
        if (field is "id" or "name")
            Assert.Throws<InvalidOperationException>(() => store.Register(plan.PlanId, wrong));
        else Assert.Throws<ArgumentException>(() => store.Register(plan.PlanId, wrong));
        Assert.Null(store.Read(plan.PlanId));
    }

    [Fact]
    public void Um7ExpectedGroupMigrationDoesNotAutoEnrollAndRejectsStalePlan()
    {
        using var file = new TestFile();
        var plan = ExpectedUm7Policy(file.Path);
        Assert.True(new UserManager7ExpectedPolicyStore(file.Path).Register(plan));
        using (var c = DatabaseStore.OpenExisting(file.Path)) RecreateLegacyFixture(c, 22);
        using (var c = DatabaseStore.OpenExisting(file.Path))
            Assert.Equal((long)DatabaseStore.CurrentSchemaVersion, Scalar(c, "PRAGMA user_version;"));
        var store = new UserManager7ExpectedGroupPolicyStore(file.Path);
        Assert.Null(store.Read(plan.PlanId));
        using (var c = DatabaseStore.OpenExisting(file.Path))
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT INTO um7_expected_group_policies SELECT PlanId,'other','*9','chap','','' FROM um7_expected_policies;"));
        Assert.True(store.Register(plan.PlanId, ExpectedUm7Group(plan)));
        using (var c = DatabaseStore.OpenExisting(file.Path))
            Execute(c, "UPDATE plans SET Name='changed';");
        Assert.Throws<InvalidOperationException>(() => store.Read(plan.PlanId));
        Assert.Throws<InvalidOperationException>(() => store.Register(plan.PlanId, ExpectedUm7Group(plan)));
    }

    [Fact]
    public void Um7ExpectedGroupConcurrentRegistrationHasOneWinner()
    {
        using var file = new TestFile();
        var plan = ExpectedUm7Policy(file.Path);
        Assert.True(new UserManager7ExpectedPolicyStore(file.Path).Register(plan));
        var group = ExpectedUm7Group(plan);
        bool first = false, second = false;
        Parallel.Invoke(
            () => first = new UserManager7ExpectedGroupPolicyStore(file.Path).Register(plan.PlanId, group),
            () => second = new UserManager7ExpectedGroupPolicyStore(file.Path).Register(plan.PlanId, group));
        Assert.NotEqual(first, second);
        Assert.Equal(group, new UserManager7ExpectedGroupPolicyStore(file.Path).Read(plan.PlanId));
    }

    private static UserManager7ExpectedPolicy SeedUm7IndividualBaseline(string path)
    {
        var plan = ExpectedUm7Policy(path);
        Assert.True(new UserManager7ExpectedPolicyStore(path).Register(plan));
        Assert.True(new UserManager7ExpectedGroupPolicyStore(path).Register(plan.PlanId, ExpectedUm7Group(plan)));
        return plan;
    }

    [Fact]
    public void Um7ExpectedIndividualRegistrationIsImmutableAndRestoreCannotLoseIt()
    {
        using var file = new TestFile();
        using var before = new TestFile();
        using var same = new TestFile();
        var plan = SeedUm7IndividualBaseline(file.Path);
        var store = new UserManager7ExpectedIndividualPolicyStore(file.Path);
        Assert.Null(store.Read(plan.PlanId));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = before.OpenRaw()) c.BackupDatabase(copy);
        Assert.True(store.Register(plan.PlanId, 1));
        Assert.False(store.Register(plan.PlanId, 1));
        Assert.Equal(1, store.Read(plan.PlanId));
        Assert.Throws<InvalidOperationException>(() => store.Register(plan.PlanId, 2));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        {
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE um7_expected_individual_policies SET SharedUsers=2;"));
            Assert.Throws<SqliteException>(() => Execute(c, "DELETE FROM um7_expected_individual_policies;"));
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT OR REPLACE INTO um7_expected_individual_policies SELECT * FROM um7_expected_individual_policies;"));
            using var copy = same.OpenRaw();
            c.BackupDatabase(copy);
        }
        UserManager7ExpectedIndividualPolicyStore.RequireEquivalentForRestore(file.Path, same.Path);
        Assert.Throws<InvalidOperationException>(() => UserManager7ExpectedIndividualPolicyStore.RequireEquivalentForRestore(file.Path, before.Path));
        Assert.Throws<InvalidOperationException>(() => UserManager7ExpectedIndividualPolicyStore.RequireEquivalentForRestore(before.Path, file.Path));
    }

    [Fact]
    public void Um7ExpectedIndividualRegistrationRequiresExplicitGroupAndPositiveCount()
    {
        using var file = new TestFile();
        var plan = ExpectedUm7Policy(file.Path);
        var store = new UserManager7ExpectedIndividualPolicyStore(file.Path);
        Assert.Throws<InvalidOperationException>(() => store.Register(plan.PlanId, 1));
        Assert.True(new UserManager7ExpectedPolicyStore(file.Path).Register(plan));
        Assert.Throws<InvalidOperationException>(() => store.Register(plan.PlanId, 1));
        Assert.True(new UserManager7ExpectedGroupPolicyStore(file.Path).Register(plan.PlanId, ExpectedUm7Group(plan)));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.Register(plan.PlanId, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.Register(plan.PlanId, -1));
        Assert.Throws<InvalidOperationException>(() => store.Register(Guid.NewGuid(), 1));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        {
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT INTO um7_expected_individual_policies SELECT PlanId,0 FROM um7_expected_group_policies;"));
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT INTO um7_expected_individual_policies SELECT PlanId,2147483648 FROM um7_expected_group_policies;"));
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT INTO um7_expected_individual_policies SELECT PlanId,1.5 FROM um7_expected_group_policies;"));
        }
        Assert.Null(store.Read(plan.PlanId));
        Assert.True(store.Register(plan.PlanId, int.MaxValue));
        Assert.Equal(int.MaxValue, store.Read(plan.PlanId));
    }

    [Fact]
    public void Um7ExpectedIndividualMigrationDoesNotAutoEnrollAndRejectsStalePlan()
    {
        using var file = new TestFile();
        var plan = SeedUm7IndividualBaseline(file.Path);
        using (var c = DatabaseStore.OpenExisting(file.Path)) RecreateLegacyFixture(c, 23);
        using (var c = DatabaseStore.OpenExisting(file.Path))
            Assert.Equal((long)DatabaseStore.CurrentSchemaVersion, Scalar(c, "PRAGMA user_version;"));
        var store = new UserManager7ExpectedIndividualPolicyStore(file.Path);
        Assert.Null(store.Read(plan.PlanId));
        Assert.True(store.Register(plan.PlanId, 1));
        using (var c = DatabaseStore.OpenExisting(file.Path))
            Execute(c, "UPDATE plans SET Name='changed';");
        Assert.Throws<InvalidOperationException>(() => store.Read(plan.PlanId));
        Assert.Throws<InvalidOperationException>(() => store.Register(plan.PlanId, 1));
    }

    [Fact]
    public void Um7ExpectedIndividualConcurrentRegistrationHasOneWinner()
    {
        using var file = new TestFile();
        var plan = SeedUm7IndividualBaseline(file.Path);
        bool first = false, second = false;
        Parallel.Invoke(
            () => first = new UserManager7ExpectedIndividualPolicyStore(file.Path).Register(plan.PlanId, 1),
            () => second = new UserManager7ExpectedIndividualPolicyStore(file.Path).Register(plan.PlanId, 1));
        Assert.NotEqual(first, second);
        Assert.Equal(1, new UserManager7ExpectedIndividualPolicyStore(file.Path).Read(plan.PlanId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("01")]
    [InlineData("+1")]
    [InlineData(" 1")]
    [InlineData("2147483648")]
    public void Um7ExpectedIndividualRejectsNonCanonicalSharedUsers(string? value) =>
        Assert.Throws<ArgumentException>(() => UserManager7ExpectedIndividualPolicyStore.ParseSharedUsers(value));

    [Theory]
    [InlineData("1", 1)]
    [InlineData("2147483647", int.MaxValue)]
    public void Um7ExpectedIndividualParsesExplicitPositiveSharedUsers(string value, int count) =>
        Assert.Equal(count, UserManager7ExpectedIndividualPolicyStore.ParseSharedUsers(value));

    // Synthetic review only. Real activation authority is deliberately absent.
    [SupportedOSPlatform("windows")]
    private static UserManager7IndividualPolicyAudit SeedUm7ActivationReview(string path, bool recovered = false,
        bool registerIndividual = true)
    {
        Guid id = SeedUm7LinkScope(path, recovered);
        var journal = new UserManager7ProfileLinkJournal(path);
        var creation = new UserManager7CreateClaimStore(path).ReadProfileLinkScope(id);
        Assert.True(journal.TryClaimForQualification(ClearUm7LinkReview(creation)));
        var row = new UserManager7Assignment("*4", creation.Intent.Username, creation.Intent.ProfileName, "running", "");
        if (recovered)
            Assert.True(journal.TryRecordLinkRecovery(new(journal.ReadUncertainLinkScope(id), row)));
        else
        {
            Assert.True(journal.TryRecordAcknowledgement(creation, journal.Read(id)!,
                new(UserManager7ProfileLinkWireOutcome.Acknowledged, "*4")));
            Assert.True(journal.TryRecordLinkObservation(new(journal.ReadAcknowledgedLinkScope(id), row)));
        }
        var scope = journal.ReadPositiveLinkScope(id);
        var i = creation.Intent;
        var plan = new UserManager7ExpectedPolicy(i.PlanId, i.BackendId, i.RouterId, i.PlanName,
            i.LeafSha256, i.GroupName, "*3",
            new(new("*2", i.ProfileName, "1d", "first-auth", "off"),
                [new("*5", i.ProfileName, "base", null, null, null)],
                [new("*7", "base", "0", null, "100", "1h", "1000", "2000", null, null)]));
        var group = ExpectedUm7Group(plan);
        Assert.True(new UserManager7ExpectedPolicyStore(path).Register(plan));
        Assert.True(new UserManager7ExpectedGroupPolicyStore(path).Register(i.PlanId, group));
        if (registerIndividual) Assert.True(new UserManager7ExpectedIndividualPolicyStore(path).Register(i.PlanId, 1));
        return new(new(new(scope, row, plan.Policy), group),
            new("*1", i.Username, i.GroupName, "1", "", ""));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SupportedOSPlatform("windows")]
    public void Um7ActivationPreparationIsImmutableAndRestoreCannotLoseIt(bool recovered)
    {
        using var file = new TestFile();
        using var before = new TestFile();
        using var same = new TestFile();
        var review = SeedUm7ActivationReview(file.Path, recovered);
        Guid id = review.GroupAudit.LinkAudit.Scope.Creation.Intent.ReservationId;
        var store = new UserManager7ActivationPreparationStore(file.Path);
        Assert.Null(store.Read(id));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = before.OpenRaw()) c.BackupDatabase(copy);
        Assert.True(store.TryPrepare(review));
        Assert.False(store.TryPrepare(review));
        Assert.Equal("*4", new UserManager7ActivationPreparationStore(file.Path).Read(id));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        {
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE um7_activation_preparations SET AssignmentRemoteId='*9';"));
            Assert.Throws<SqliteException>(() => Execute(c, "DELETE FROM um7_activation_preparations;"));
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT OR REPLACE INTO um7_activation_preparations SELECT * FROM um7_activation_preparations;"));
            using var copy = same.OpenRaw();
            c.BackupDatabase(copy);
        }
        UserManager7ActivationPreparationStore.RequireEquivalentForRestore(file.Path, same.Path);
        Assert.Throws<InvalidOperationException>(() => UserManager7ActivationPreparationStore.RequireEquivalentForRestore(file.Path, before.Path));
        Assert.Throws<InvalidOperationException>(() => UserManager7ActivationPreparationStore.RequireEquivalentForRestore(before.Path, file.Path));
    }

    [Theory]
    [InlineData("assignment")]
    [InlineData("state")]
    [InlineData("group")]
    [InlineData("shared")]
    [InlineData("attributes")]
    [SupportedOSPlatform("windows")]
    public void Um7ActivationPreparationRejectsMismatchedReview(string field)
    {
        using var file = new TestFile();
        var review = SeedUm7ActivationReview(file.Path);
        var audit = review.GroupAudit.LinkAudit;
        var wrong = field switch
        {
            "assignment" => review with { GroupAudit = review.GroupAudit with
                { LinkAudit = audit with { Observation = audit.Observation with { RemoteId = "*9" } } } },
            "state" => review with { GroupAudit = review.GroupAudit with
                { LinkAudit = audit with { Observation = audit.Observation with { StateRaw = "used" } } } },
            "group" => review with { GroupAudit = review.GroupAudit with
                { Group = review.GroupAudit.Group with { OuterAuthsRaw = "pap" } } },
            "shared" => review with { User = review.User with { SharedUsersRaw = "2" } },
            _ => review with { User = review.User with { AttributesRaw = "override" } }
        };
        var store = new UserManager7ActivationPreparationStore(file.Path);
        if (field is "assignment" or "state")
            Assert.Throws<InvalidDataException>(() => store.TryPrepare(wrong));
        else Assert.Throws<InvalidOperationException>(() => store.TryPrepare(wrong));
        Assert.Null(store.Read(audit.Scope.Creation.Intent.ReservationId));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Um7ActivationPreparationRequiresAllBaselinesAndExactLocalScope()
    {
        using var file = new TestFile();
        var review = SeedUm7ActivationReview(file.Path, registerIndividual: false);
        var id = review.GroupAudit.LinkAudit.Scope.Creation.Intent.ReservationId;
        var plan = review.GroupAudit.LinkAudit.Scope.Creation.Intent.PlanId;
        var store = new UserManager7ActivationPreparationStore(file.Path);
        Assert.Throws<InvalidOperationException>(() => store.TryPrepare(review));
        using (var c = DatabaseStore.OpenExisting(file.Path))
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT INTO um7_activation_preparations SELECT ReservationId,'*4' FROM um7_profile_link_claims;"));
        Assert.True(new UserManager7ExpectedIndividualPolicyStore(file.Path).Register(plan, 1));
        using (var c = DatabaseStore.OpenExisting(file.Path))
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT INTO um7_activation_preparations SELECT ReservationId,'*9' FROM um7_profile_link_claims;"));
        Assert.True(store.TryPrepare(review));
        using (var c = DatabaseStore.OpenExisting(file.Path))
            Execute(c, "UPDATE plans SET Name='changed';");
        Assert.Throws<InvalidOperationException>(() => store.Read(id));
        Assert.Throws<InvalidOperationException>(() => store.TryPrepare(review));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Um7ActivationPreparationConcurrentRegistrationHasOneWinner()
    {
        using var file = new TestFile();
        var review = SeedUm7ActivationReview(file.Path);
        bool first = false, second = false;
        Parallel.Invoke(
            () => first = new UserManager7ActivationPreparationStore(file.Path).TryPrepare(review),
            () => second = new UserManager7ActivationPreparationStore(file.Path).TryPrepare(review));
        Assert.NotEqual(first, second);
        Assert.Equal("*4", new UserManager7ActivationPreparationStore(file.Path)
            .Read(review.GroupAudit.LinkAudit.Scope.Creation.Intent.ReservationId));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Um7ActivationPreparationMigrationDoesNotAutoPrepare()
    {
        using var file = new TestFile();
        var review = SeedUm7ActivationReview(file.Path);
        var id = review.GroupAudit.LinkAudit.Scope.Creation.Intent.ReservationId;
        using (var c = DatabaseStore.OpenExisting(file.Path)) RecreateLegacyFixture(c, 24);
        using (var c = DatabaseStore.OpenExisting(file.Path))
            Assert.Equal((long)DatabaseStore.CurrentSchemaVersion, Scalar(c, "PRAGMA user_version;"));
        var store = new UserManager7ActivationPreparationStore(file.Path);
        Assert.Null(store.Read(id));
        Assert.True(store.TryPrepare(review));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SupportedOSPlatform("windows")]
    public void Um7ActivationQualificationClaimCannotBeRearmedOrRestoredBackward(bool recovered)
    {
        using var file = new TestFile();
        using var before = new TestFile();
        using var claimed = new TestFile();
        using var same = new TestFile();
        var review = SeedUm7ActivationReview(file.Path, recovered);
        var id = review.GroupAudit.LinkAudit.Scope.Creation.Intent.ReservationId;
        string digest = new('A', 64);
        var store = new UserManager7ActivationQualificationClaimStore(file.Path);
        Assert.True(new UserManager7ActivationPreparationStore(file.Path).TryPrepare(review));
        Assert.Null(store.Read(id));
        Assert.False(store.TryMarkIndeterminate(id));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = before.OpenRaw()) c.BackupDatabase(copy);
        Assert.True(store.TryClaimForQualification(review, digest));
        Assert.False(store.TryClaimForQualification(review, digest));
        Assert.Equal(new UserManager7ActivationQualificationClaim("*4", digest,
            UserManager7ActivationQualificationState.Claimed), store.Read(id));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = claimed.OpenRaw()) c.BackupDatabase(copy);
        Assert.True(store.TryMarkIndeterminate(id));
        Assert.False(store.TryMarkIndeterminate(id));
        Assert.False(store.TryClaimForQualification(review, digest));
        Assert.Throws<InvalidOperationException>(() => store.TryClaimForQualification(review, new string('B', 64)));
        Assert.Equal(new UserManager7ActivationQualificationClaim("*4", digest,
            UserManager7ActivationQualificationState.Indeterminate),
            new UserManager7ActivationQualificationClaimStore(file.Path).Read(id));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        {
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE um7_activation_qualification_claims SET State=2;"));
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE um7_activation_qualification_claims SET EvidenceSha256=hex(randomblob(32));"));
            Assert.Throws<SqliteException>(() => Execute(c, "DELETE FROM um7_activation_qualification_claims;"));
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT OR REPLACE INTO um7_activation_qualification_claims SELECT ReservationId,AssignmentRemoteId,EvidenceSha256,2 FROM um7_activation_qualification_claims;"));
            using var copy = same.OpenRaw();
            c.BackupDatabase(copy);
        }
        UserManager7ActivationQualificationClaimStore.RequireEquivalentForRestore(file.Path, same.Path);
        Assert.Throws<InvalidOperationException>(() => UserManager7ActivationQualificationClaimStore.RequireEquivalentForRestore(file.Path, before.Path));
        Assert.Throws<InvalidOperationException>(() => UserManager7ActivationQualificationClaimStore.RequireEquivalentForRestore(file.Path, claimed.Path));
        Assert.Throws<InvalidOperationException>(() => UserManager7ActivationQualificationClaimStore.RequireEquivalentForRestore(before.Path, file.Path));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Um7ActivationQualificationClaimRequiresPreparationAndMatchingReview()
    {
        using var file = new TestFile();
        var review = SeedUm7ActivationReview(file.Path);
        var id = review.GroupAudit.LinkAudit.Scope.Creation.Intent.ReservationId;
        string digest = new('A', 64);
        var store = new UserManager7ActivationQualificationClaimStore(file.Path);
        Assert.Throws<InvalidOperationException>(() => store.TryClaimForQualification(review, digest));
        Assert.True(new UserManager7ActivationPreparationStore(file.Path).TryPrepare(review));
        var wrong = review with { User = review.User with { SharedUsersRaw = "2" } };
        Assert.Throws<InvalidOperationException>(() => store.TryClaimForQualification(wrong, digest));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        {
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT INTO um7_activation_qualification_claims SELECT ReservationId,'*9',hex(randomblob(32)),2 FROM um7_activation_preparations;"));
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT INTO um7_activation_qualification_claims SELECT ReservationId,AssignmentRemoteId,hex(randomblob(32)),3 FROM um7_activation_preparations;"));
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT INTO um7_activation_qualification_claims SELECT ReservationId,AssignmentRemoteId,hex(zeroblob(32)),2 FROM um7_activation_preparations;"));
        }
        Assert.Null(store.Read(id));
        Assert.True(store.TryClaimForQualification(review, digest));
        using (var c = DatabaseStore.OpenExisting(file.Path))
            Execute(c, "UPDATE plans SET Name='changed';");
        Assert.Throws<InvalidOperationException>(() => store.Read(id));
        Assert.Throws<InvalidOperationException>(() => store.TryMarkIndeterminate(id));
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("zero")]
    [InlineData("lower")]
    [InlineData("invalid")]
    [SupportedOSPlatform("windows")]
    public void Um7ActivationQualificationClaimRejectsMalformedEvidenceDigest(string value)
    {
        using var file = new TestFile();
        var review = SeedUm7ActivationReview(file.Path);
        Assert.True(new UserManager7ActivationPreparationStore(file.Path).TryPrepare(review));
        var store = new UserManager7ActivationQualificationClaimStore(file.Path);
        string digest = value switch
        {
            "zero" => new string('0', 64), "lower" => new string('a', 64),
            "invalid" => new string('G', 64), _ => value
        };
        Assert.Throws<ArgumentException>(() => store.TryClaimForQualification(review, digest));
        Assert.Null(store.Read(review.GroupAudit.LinkAudit.Scope.Creation.Intent.ReservationId));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Um7ActivationQualificationClaimConcurrentAttemptsHaveOneWinner()
    {
        using var file = new TestFile();
        var review = SeedUm7ActivationReview(file.Path);
        Assert.True(new UserManager7ActivationPreparationStore(file.Path).TryPrepare(review));
        string digest = new('A', 64);
        bool first = false, second = false;
        Parallel.Invoke(
            () => first = new UserManager7ActivationQualificationClaimStore(file.Path).TryClaimForQualification(review, digest),
            () => second = new UserManager7ActivationQualificationClaimStore(file.Path).TryClaimForQualification(review, digest));
        Assert.NotEqual(first, second);
        var id = review.GroupAudit.LinkAudit.Scope.Creation.Intent.ReservationId;
        Assert.Equal(UserManager7ActivationQualificationState.Claimed,
            new UserManager7ActivationQualificationClaimStore(file.Path).Read(id)!.State);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Um7ActivationQualificationClaimMigrationDoesNotAutoClaim()
    {
        using var file = new TestFile();
        var review = SeedUm7ActivationReview(file.Path);
        var id = review.GroupAudit.LinkAudit.Scope.Creation.Intent.ReservationId;
        Assert.True(new UserManager7ActivationPreparationStore(file.Path).TryPrepare(review));
        using (var c = DatabaseStore.OpenExisting(file.Path)) RecreateLegacyFixture(c, 25);
        using (var c = DatabaseStore.OpenExisting(file.Path))
            Assert.Equal((long)DatabaseStore.CurrentSchemaVersion, Scalar(c, "PRAGMA user_version;"));
        var store = new UserManager7ActivationQualificationClaimStore(file.Path);
        Assert.Null(store.Read(id));
        Assert.True(store.TryClaimForQualification(review, new string('A', 64)));
    }

    private static string ReviewHash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    [Theory]
    [InlineData("valid")]
    [InlineData("recovered")]
    [InlineData("concurrent")]
    [InlineData("missing-preparation")]
    [InlineData("wrong-scope")]
    [InlineData("bad-signature")]
    [InlineData("wrong-challenge")]
    [InlineData("expired")]
    [InlineData("before-issue")]
    [InlineData("beyond-window")]
    [InlineData("changed-pin")]
    [InlineData("migration")]
    [SupportedOSPlatform("windows")]
    public void Um7DurableReviewChallengeIsBoundAndCannotBeReused(string scenario)
    {
        using var file = new TestFile();
        using var before = new TestFile();
        using var issued = new TestFile();
        using var same = new TestFile();
        var review = SeedUm7ActivationReview(file.Path, scenario == "recovered");
        var scope = review.GroupAudit.LinkAudit.Scope;
        var i = scope.Creation.Intent;
        var expected = new UserManager7LabEvidenceScope(i.RouterId, i.ReservationId, i.LeafSha256,
            scope.Claim.AccountRemoteId, scope.AssignmentRemoteId, new string('b', 40), "isolated-test", "7.21.1", "7.21.1");
        var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        byte[] trace = "synthetic fixture only"u8.ToArray();
        var evidence = new UserManager7LabEvidence(expected, "7.21.1", "7.21.1", "reviewer-01",
            now.AddHours(-1), ReviewHash(trace), UserManager7SignedLabEvidence.RequiredCaseMask);
        using var reviewer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var op = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] reviewerKey = reviewer.ExportSubjectPublicKeyInfo(), operatorKey = op.ExportSubjectPublicKeyInfo();
        string reviewerPin = ReviewHash(reviewerKey), operatorPin = ReviewHash(operatorKey);
        byte[] evidenceBytes = UserManager7SignedLabEvidence.Encode(evidence);
        byte[] evidenceSignature = reviewer.SignData(evidenceBytes, HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var store = new UserManager7ReviewChallengeStore(file.Path);
        UserManager7ReviewChallenge Issue() => store.Issue(review, evidence, expected, evidence.ReviewerId,
            reviewerKey, reviewerPin, trace, evidenceSignature, "operator-01", operatorPin, now);
        if (scenario == "missing-preparation")
        {
            Assert.Throws<InvalidOperationException>(() => Issue());
            Assert.Null(store.Read(i.ReservationId));
            return;
        }
        Assert.True(new UserManager7ActivationPreparationStore(file.Path).TryPrepare(review));
        if (scenario == "wrong-scope")
        {
            expected = expected with { RouterId = Guid.NewGuid() };
            evidence = evidence with { Scope = expected };
            evidenceSignature = reviewer.SignData(UserManager7SignedLabEvidence.Encode(evidence),
                HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            Assert.Throws<InvalidOperationException>(() => Issue());
            Assert.Null(store.Read(i.ReservationId));
            return;
        }
        if (scenario == "migration")
        {
            using (var c = DatabaseStore.OpenExisting(file.Path)) RecreateLegacyFixture(c, 26);
            using (var c = DatabaseStore.OpenExisting(file.Path))
                Assert.Equal((long)DatabaseStore.CurrentSchemaVersion, Scalar(c, "PRAGMA user_version;"));
            Assert.Null(store.Read(i.ReservationId));
        }
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = before.OpenRaw()) c.BackupDatabase(copy);
        var challenge = Issue();
        Assert.Equal(challenge, store.Read(i.ReservationId));
        Assert.Throws<InvalidOperationException>(() => Issue());
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = issued.OpenRaw()) c.BackupDatabase(copy);

        var approval = new UserManager7OperatorReview(challenge.ChallengeId, challenge.OperatorId,
            challenge.EvidenceSha256, reviewerPin, now, now.AddMinutes(4));
        var clock = now.AddMinutes(1);
        approval = scenario switch
        {
            "wrong-challenge" => approval with { ChallengeId = Guid.NewGuid() },
            "before-issue" => approval with { IssuedAtUtc = now.AddSeconds(-1) },
            "beyond-window" => approval with { IssuedAtUtc = now.AddMinutes(1), ExpiresAtUtc = now.AddMinutes(6) },
            _ => approval
        };
        if (scenario == "expired") clock = challenge.ExpiresAtUtc;
        byte[] signature = op.SignData(UserManager7DualSignedReview.Encode(approval),
            HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        if (scenario == "bad-signature") signature[0] ^= 1;
        if (scenario == "changed-pin") operatorPin = new string('F', 64);
        bool Consume() => new UserManager7ReviewChallengeStore(file.Path).Consume(review, evidence, expected,
            evidence.ReviewerId, reviewerKey, reviewerPin, trace, evidenceSignature, approval,
            challenge.OperatorId, operatorKey, operatorPin, signature, clock);

        if (scenario is "bad-signature" or "wrong-challenge")
        {
            Assert.Throws<InvalidDataException>(() => Consume());
            Assert.Equal(challenge, store.Read(i.ReservationId));
            return;
        }
        if (scenario is "expired" or "before-issue" or "beyond-window" or "changed-pin")
        {
            Assert.Throws<InvalidOperationException>(() => Consume());
            Assert.Equal(challenge, store.Read(i.ReservationId));
            return;
        }
        if (scenario == "concurrent")
        {
            bool first = false, second = false;
            Parallel.Invoke(() => first = Consume(), () => second = Consume());
            Assert.NotEqual(first, second);
        }
        else Assert.True(Consume());
        Assert.False(Consume());
        string approvalDigest = ReviewHash(UserManager7DualSignedReview.Encode(approval));
        Assert.Equal(challenge with { ApprovalSha256 = approvalDigest }, store.Read(i.ReservationId));
        Assert.Throws<InvalidOperationException>(() => Issue());
        using (var c = DatabaseStore.OpenExisting(file.Path))
        {
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE um7_review_challenges SET ApprovalSha256=NULL;"));
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE um7_review_challenges SET ApprovalSha256=hex(randomblob(32));"));
            Assert.Throws<SqliteException>(() => Execute(c, "DELETE FROM um7_review_challenges;"));
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT OR REPLACE INTO um7_review_challenges SELECT ReservationId,ChallengeId,EvidenceSha256,ReviewerPin,OperatorPin,ReviewerId,OperatorId,IssuedTicks,ExpiresTicks,NULL FROM um7_review_challenges;"));
            using var copy = same.OpenRaw();
            c.BackupDatabase(copy);
        }
        UserManager7ReviewChallengeStore.RequireEquivalentForRestore(file.Path, same.Path);
        Assert.Throws<InvalidOperationException>(() => UserManager7ReviewChallengeStore.RequireEquivalentForRestore(file.Path, before.Path));
        Assert.Throws<InvalidOperationException>(() => UserManager7ReviewChallengeStore.RequireEquivalentForRestore(file.Path, issued.Path));
        Assert.Throws<InvalidOperationException>(() => UserManager7ReviewChallengeStore.RequireEquivalentForRestore(issued.Path, file.Path));
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("recovered")]
    [InlineData("concurrent")]
    [InlineData("standalone-consumed")]
    [InlineData("legacy-pair-migration")]
    [InlineData("legacy-claim")]
    [InlineData("claim-after-issue")]
    [InlineData("bad-signature")]
    [InlineData("expired")]
    [InlineData("rollback")]
    [InlineData("migration")]
    [SupportedOSPlatform("windows")]
    public void Um7ReviewedClaimIsAtomicAndCannotPromoteLegacyRecords(string scenario)
    {
        using var file = new TestFile();
        using var before = new TestFile();
        using var same = new TestFile();
        var review = SeedUm7ActivationReview(file.Path, scenario == "recovered");
        var scope = review.GroupAudit.LinkAudit.Scope;
        var i = scope.Creation.Intent;
        var expected = new UserManager7LabEvidenceScope(i.RouterId, i.ReservationId, i.LeafSha256,
            scope.Claim.AccountRemoteId, scope.AssignmentRemoteId, new string('b', 40), "isolated-test", "7.21.1", "7.21.1");
        var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        byte[] trace = "synthetic fixture only"u8.ToArray();
        var evidence = new UserManager7LabEvidence(expected, "7.21.1", "7.21.1", "reviewer-01",
            now.AddHours(-1), ReviewHash(trace), UserManager7SignedLabEvidence.RequiredCaseMask);
        using var reviewer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var op = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] reviewerKey = reviewer.ExportSubjectPublicKeyInfo(), operatorKey = op.ExportSubjectPublicKeyInfo();
        string reviewerPin = ReviewHash(reviewerKey), operatorPin = ReviewHash(operatorKey);
        byte[] evidenceSignature = reviewer.SignData(UserManager7SignedLabEvidence.Encode(evidence),
            HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var challenges = new UserManager7ReviewChallengeStore(file.Path);
        var claims = new UserManager7ActivationQualificationClaimStore(file.Path);
        var provenance = new UserManager7ReviewedActivationClaimStore(file.Path);
        var recovery = new UserManager7ActivationRecoveryReview(file.Path);
        UserManager7ActivationRecoverySnapshot Snapshot(DateTimeOffset clock) => recovery.Read(i.ReservationId, clock);
        void RequireState(UserManager7ActivationRecoveryState state, DateTimeOffset clock) =>
            Assert.Equal(state, Snapshot(clock).State);
        RequireState(UserManager7ActivationRecoveryState.NoLocalPreparation, now);
        Assert.True(new UserManager7ActivationPreparationStore(file.Path).TryPrepare(review));
        RequireState(UserManager7ActivationRecoveryState.PreparedOnly, now);
        UserManager7ReviewChallenge Issue() => challenges.Issue(review, evidence, expected, evidence.ReviewerId,
            reviewerKey, reviewerPin, trace, evidenceSignature, "operator-01", operatorPin, now);
        if (scenario == "legacy-claim")
        {
            Assert.True(claims.TryClaimForQualification(review, new string('A', 64)));
            Assert.Throws<InvalidOperationException>(() => Issue());
            Assert.Null(provenance.Read(i.ReservationId));
            RequireState(UserManager7ActivationRecoveryState.LegacyClaim, now);
            Assert.True(claims.TryMarkIndeterminate(i.ReservationId));
            RequireState(UserManager7ActivationRecoveryState.LegacyClaimIndeterminate, now);
            return;
        }
        var challenge = Issue();
        RequireState(UserManager7ActivationRecoveryState.ChallengeNotYetValid, now.AddTicks(-1));
        RequireState(UserManager7ActivationRecoveryState.ChallengeIssued, now);
        RequireState(UserManager7ActivationRecoveryState.ChallengeIssued, challenge.ExpiresAtUtc.AddTicks(-1));
        RequireState(UserManager7ActivationRecoveryState.ChallengeExpired, challenge.ExpiresAtUtc);
        Assert.Equal(new UserManager7ActivationRecoverySnapshot(i.ReservationId,
            UserManager7ActivationRecoveryState.ChallengeIssued, scope.AssignmentRemoteId, challenge.ChallengeId, null),
            Snapshot(now));
        if (scenario == "migration")
        {
            using (var c = DatabaseStore.OpenExisting(file.Path)) RecreateLegacyFixture(c, 27);
            using (var c = DatabaseStore.OpenExisting(file.Path))
                Assert.Equal((long)DatabaseStore.CurrentSchemaVersion, Scalar(c, "PRAGMA user_version;"));
            Assert.Equal(challenge, challenges.Read(i.ReservationId));
            Assert.Null(provenance.Read(i.ReservationId));
        }
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = before.OpenRaw()) c.BackupDatabase(copy);
        var approval = new UserManager7OperatorReview(challenge.ChallengeId, challenge.OperatorId,
            challenge.EvidenceSha256, reviewerPin, now, now.AddMinutes(4));
        byte[] signature = op.SignData(UserManager7DualSignedReview.Encode(approval),
            HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var clock = scenario == "expired" ? challenge.ExpiresAtUtc : now.AddMinutes(1);
        bool Consume() => challenges.Consume(review, evidence, expected, evidence.ReviewerId, reviewerKey,
            reviewerPin, trace, evidenceSignature, approval, challenge.OperatorId, operatorKey, operatorPin, signature, clock);
        bool Atomic() => new UserManager7ReviewChallengeStore(file.Path).ConsumeAndClaimForQualification(review,
            evidence, expected, evidence.ReviewerId, reviewerKey, reviewerPin, trace, evidenceSignature, approval,
            challenge.OperatorId, operatorKey, operatorPin, signature, clock);

        if (scenario == "legacy-pair-migration")
        {
            Assert.True(Consume());
            Assert.True(claims.TryClaimForQualification(review, challenge.EvidenceSha256));
            using (var c = DatabaseStore.OpenExisting(file.Path)) RecreateLegacyFixture(c, 27);
            using (var c = DatabaseStore.OpenExisting(file.Path))
                Assert.Equal((long)DatabaseStore.CurrentSchemaVersion, Scalar(c, "PRAGMA user_version;"));
            Assert.NotNull(challenges.Read(i.ReservationId)!.ApprovalSha256);
            Assert.NotNull(claims.Read(i.ReservationId));
            Assert.Null(provenance.Read(i.ReservationId));
            RequireState(UserManager7ActivationRecoveryState.IndependentRecordsRequireReconciliation, now);
            Assert.Throws<InvalidOperationException>(() => Atomic());
            return;
        }
        if (scenario == "standalone-consumed")
        {
            Assert.True(Consume());
            RequireState(UserManager7ActivationRecoveryState.StandaloneConsumed, now);
            RequireState(UserManager7ActivationRecoveryState.StandaloneConsumed, challenge.ExpiresAtUtc);
            Assert.Throws<InvalidOperationException>(() => Atomic());
            Assert.Null(claims.Read(i.ReservationId));
            Assert.Null(provenance.Read(i.ReservationId));
            return;
        }
        if (scenario == "claim-after-issue")
        {
            Assert.True(claims.TryClaimForQualification(review, challenge.EvidenceSha256));
            Assert.Throws<InvalidOperationException>(() => Atomic());
            Assert.Throws<InvalidOperationException>(() => Consume());
            Assert.Equal(challenge, challenges.Read(i.ReservationId));
            Assert.Null(provenance.Read(i.ReservationId));
            RequireState(UserManager7ActivationRecoveryState.IndependentRecordsRequireReconciliation, now);
            return;
        }
        if (scenario == "bad-signature") signature[0] ^= 1;
        if (scenario == "rollback")
        {
            // Inject a failure at the last write; earlier two writes must roll back.
            using (var c = DatabaseStore.OpenExisting(file.Path))
                Execute(c, "CREATE TRIGGER test_reviewed_failure BEFORE INSERT ON um7_reviewed_activation_claims BEGIN SELECT RAISE(ABORT,'synthetic failure'); END;");
            Assert.Throws<SqliteException>(() => Atomic());
            Assert.Equal(challenge, challenges.Read(i.ReservationId));
            Assert.Null(claims.Read(i.ReservationId));
            Assert.Null(provenance.Read(i.ReservationId));
            using (var c = DatabaseStore.OpenExisting(file.Path)) Execute(c, "DROP TRIGGER test_reviewed_failure;");
        }
        if (scenario is "expired" or "bad-signature")
        {
            if (scenario == "expired") Assert.Throws<InvalidOperationException>(() => Atomic());
            else Assert.Throws<InvalidDataException>(() => Atomic());
            Assert.Equal(challenge, challenges.Read(i.ReservationId));
            Assert.Null(claims.Read(i.ReservationId));
            Assert.Null(provenance.Read(i.ReservationId));
            return;
        }
        if (scenario == "concurrent")
        {
            bool first = false, second = false;
            Parallel.Invoke(() => first = Atomic(), () => second = Atomic());
            Assert.NotEqual(first, second);
        }
        else Assert.True(Atomic());
        Assert.False(Atomic());
        Assert.False(Consume());
        string digest = ReviewHash(UserManager7DualSignedReview.Encode(approval));
        Assert.Equal(challenge with { ApprovalSha256 = digest }, challenges.Read(i.ReservationId));
        Assert.Equal(new UserManager7ActivationQualificationClaim(scope.AssignmentRemoteId,
            challenge.EvidenceSha256, UserManager7ActivationQualificationState.Claimed), claims.Read(i.ReservationId));
        Assert.Equal(new UserManager7ReviewedActivationClaim(challenge.ChallengeId, digest), provenance.Read(i.ReservationId));
        RequireState(UserManager7ActivationRecoveryState.ReviewedClaimed, now);
        RequireState(UserManager7ActivationRecoveryState.ReviewedClaimed, challenge.ExpiresAtUtc);
        Assert.True(claims.TryMarkIndeterminate(i.ReservationId));
        RequireState(UserManager7ActivationRecoveryState.ReviewedIndeterminate, now);
        Assert.Equal(new UserManager7ActivationRecoverySnapshot(i.ReservationId,
            UserManager7ActivationRecoveryState.ReviewedIndeterminate, scope.AssignmentRemoteId,
            challenge.ChallengeId, UserManager7ActivationQualificationState.Indeterminate), Snapshot(now));
        Assert.False(Atomic());
        Assert.Equal(UserManager7ActivationQualificationState.Indeterminate, claims.Read(i.ReservationId)!.State);
        using (var c = DatabaseStore.OpenExisting(file.Path))
        {
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE um7_reviewed_activation_claims SET ApprovalSha256=hex(randomblob(32));"));
            Assert.Throws<SqliteException>(() => Execute(c, "DELETE FROM um7_reviewed_activation_claims;"));
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT OR REPLACE INTO um7_reviewed_activation_claims SELECT * FROM um7_reviewed_activation_claims;"));
            using var copy = same.OpenRaw();
            c.BackupDatabase(copy);
        }
        UserManager7ReviewedActivationClaimStore.RequireEquivalentForRestore(file.Path, same.Path);
        Assert.Throws<InvalidOperationException>(() => UserManager7ReviewedActivationClaimStore.RequireEquivalentForRestore(file.Path, before.Path));
        Assert.Throws<InvalidOperationException>(() => UserManager7ReviewedActivationClaimStore.RequireEquivalentForRestore(before.Path, file.Path));
        // Simulate a privileged writer bypassing an immutable-row trigger.
        // Corruption must not be downgraded to a legacy or absent claim.
        using (var c = DatabaseStore.OpenExisting(file.Path))
        {
            Execute(c, "DROP TRIGGER um7_reviewed_claim_no_update;");
            Execute(c, "UPDATE um7_reviewed_activation_claims SET ApprovalSha256=hex(zeroblob(32));");
        }
        Assert.Throws<InvalidOperationException>(() => Snapshot(now));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Um7ActivationRecoveryRejectsStalePreparedScope()
    {
        using var file = new TestFile();
        var review = SeedUm7ActivationReview(file.Path);
        Guid id = review.GroupAudit.LinkAudit.Scope.Creation.Intent.ReservationId;
        Assert.True(new UserManager7ActivationPreparationStore(file.Path).TryPrepare(review));
        var reader = new UserManager7ActivationRecoveryReview(file.Path);
        var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        using (var c = DatabaseStore.OpenExisting(file.Path))
            Execute(c, "UPDATE plans SET Name='changed';");
        Assert.Throws<InvalidOperationException>(() => reader.Read(id, now));
    }

    [Fact]
    public void Um7ActivationRecoveryRejectsInvalidInputAndDoesNotCreateMissingDatabase()
    {
        using var file = new TestFile();
        var reader = new UserManager7ActivationRecoveryReview(file.Path);
        var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        Assert.Throws<ArgumentException>(() => reader.Read(Guid.Empty, now));
        Assert.Throws<ArgumentException>(() => reader.Read(Guid.NewGuid(), now.ToOffset(TimeSpan.FromHours(3))));
        Assert.Throws<ArgumentException>(() => new UserManager7ActivationRecoveryReview("relative.db").Read(Guid.NewGuid(), now));
        string missing = Path.Combine(Path.GetDirectoryName(file.Path)!, Guid.NewGuid().ToString("N") + ".db");
        Assert.Throws<SqliteException>(() => new UserManager7ActivationRecoveryReview(missing).Read(Guid.NewGuid(), now));
        Assert.False(File.Exists(missing));
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("concurrent")]
    [InlineData("missing-target")]
    [InlineData("wrong-backend")]
    [InlineData("different-profile")]
    [InlineData("stale-plan")]
    [InlineData("migration")]
    [InlineData("restore")]
    public void HotspotIntentIsDurableAndBoundToExactLocalTarget(string scenario)
    {
        using var file = new TestFile();
        using var before = new TestFile();
        using var same = new TestFile();
        Guid id = SeedReservation(file.Path, scenario == "wrong-backend" ? BackendKind.UserManager7 : BackendKind.Hotspot);
        Guid router;
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var db = Context(c)) router = db.Routers.Single().Id;
        if (scenario != "missing-target") EnrollIntentTarget(file.Path, router);
        var store = new HotspotCreateIntentStore(file.Path);
        Assert.Null(store.Read(id));
        if (scenario is "wrong-backend" or "missing-target")
        {
            Assert.Throws<InvalidOperationException>(() => store.Prepare(id, "day"));
            Assert.Null(store.Read(id));
            return;
        }
        if (scenario == "migration")
        {
            using (var c = DatabaseStore.OpenExisting(file.Path)) RecreateLegacyFixture(c, 28);
            using (var c = DatabaseStore.OpenExisting(file.Path))
                Assert.Equal((long)DatabaseStore.CurrentSchemaVersion, Scalar(c, "PRAGMA user_version;"));
            Assert.Null(store.Read(id));
        }
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = before.OpenRaw()) c.BackupDatabase(copy);
        HotspotCreateIntent intent;
        if (scenario == "concurrent")
        {
            HotspotCreateIntent? first = null, second = null;
            Parallel.Invoke(() => first = new HotspotCreateIntentStore(file.Path).Prepare(id, "day"),
                () => second = new HotspotCreateIntentStore(file.Path).Prepare(id, "day"));
            Assert.NotNull(first);
            Assert.Equal(first, second);
            intent = first;
        }
        else intent = store.Prepare(id, "day");
        Assert.Equal(id, intent.ReservationId);
        Assert.Equal(router, intent.RouterId);
        Assert.Equal("001", intent.Username);
        Assert.Equal("day", intent.ProfileName);
        Assert.Equal(new string('A', 64), intent.LeafSha256);
        Assert.Equal(intent, store.Read(id));
        Assert.Equal(intent, store.Prepare(id, "day"));
        if (scenario == "different-profile")
            Assert.Throws<InvalidOperationException>(() => store.Prepare(id, "other"));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        {
            Assert.Equal(1L, Scalar(c, "SELECT count(*) FROM hotspot_create_intents;"));
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE hotspot_create_intents SET ProfileName='other';"));
            Assert.Throws<SqliteException>(() => Execute(c, "DELETE FROM hotspot_create_intents;"));
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT OR REPLACE INTO hotspot_create_intents SELECT * FROM hotspot_create_intents;"));
            using var copy = same.OpenRaw();
            c.BackupDatabase(copy);
        }
        if (scenario == "stale-plan")
        {
            using (var c = DatabaseStore.OpenExisting(file.Path)) Execute(c, "UPDATE plans SET Name='other';");
            Assert.Throws<InvalidOperationException>(() => store.Read(id));
            Assert.Throws<InvalidOperationException>(() => store.Prepare(id, "day"));
            Assert.Throws<InvalidOperationException>(() => HotspotCreateIntentStore.RequireEquivalentForRestore(file.Path, same.Path));
            return;
        }
        HotspotCreateIntentStore.RequireEquivalentForRestore(file.Path, same.Path);
        Assert.Throws<InvalidOperationException>(() => HotspotCreateIntentStore.RequireEquivalentForRestore(file.Path, before.Path));
        Assert.Throws<InvalidOperationException>(() => HotspotCreateIntentStore.RequireEquivalentForRestore(before.Path, file.Path));
    }

    [Theory]
    [InlineData("password")]
    [InlineData("username-only")]
    [InlineData("missing-intent")]
    [InlineData("stale-intent")]
    [InlineData("wrong-purpose")]
    [InlineData("migration")]
    [InlineData("restore")]
    [InlineData("invalid-password")]
    [SupportedOSPlatform("windows")]
    public void HotspotCredentialIsProtectedAndBoundToIntent(string scenario)
    {
        using var file = new TestFile();
        using var before = new TestFile();
        using var after = new TestFile();
        Guid id = SeedReservation(file.Path, BackendKind.Hotspot);
        Guid router;
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var db = Context(c)) router = db.Routers.Single().Id;
        EnrollIntentTarget(file.Path, router);
        var store = new HotspotVoucherCredentialStore(file.Path);
        Assert.Null(store.Load(id));
        if (scenario == "missing-intent")
        {
            Assert.Throws<InvalidOperationException>(() => store.SavePassword(id, "synthetic"u8));
            return;
        }
        new HotspotCreateIntentStore(file.Path).Prepare(id, "day");
        if (scenario == "migration")
        {
            using (var c = DatabaseStore.OpenExisting(file.Path)) RecreateLegacyFixture(c, 29);
            using (var c = DatabaseStore.OpenExisting(file.Path))
                Assert.Equal((long)DatabaseStore.CurrentSchemaVersion, Scalar(c, "PRAGMA user_version;"));
            Assert.Null(store.Load(id));
        }
        if (scenario == "invalid-password")
        {
            Assert.Throws<ArgumentException>(() => store.SavePassword(id, []));
            Assert.Throws<ArgumentException>(() => store.SavePassword(id, new byte[] { 0 }));
            Assert.Null(store.Load(id));
            return;
        }
        if (scenario == "wrong-purpose")
        {
            using var c = DatabaseStore.OpenExisting(file.Path);
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO hotspot_voucher_credentials(ReservationId,Mode,Envelope) VALUES($id,2,$envelope);";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$envelope", RouterCredentialProtector.Protect(id, "um7-voucher-password/v1", "synthetic"u8));
            cmd.ExecuteNonQuery();
            Assert.Throws<CryptographicException>(() => store.Load(id));
            return;
        }
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = before.OpenRaw()) c.BackupDatabase(copy);
        bool usernameOnly = scenario == "username-only";
        if (usernameOnly) store.SaveUsernameOnly(id);
        else store.SavePassword(id, "synthetic"u8);
        using (var lease = store.Load(id))
        {
            Assert.NotNull(lease);
            Assert.Equal(usernameOnly, lease.UsernameOnly);
            Assert.Equal(usernameOnly ? Array.Empty<byte>() : "synthetic"u8.ToArray(), lease.Password.ToArray());
            var retained = lease.Password;
            lease.Dispose();
            Assert.Throws<ObjectDisposedException>(() => { _ = lease.Password; });
            Assert.All(retained.ToArray(), value => Assert.Equal((byte)0, value));
        }
        Assert.Throws<SqliteException>(() => store.SaveUsernameOnly(id));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        {
            Assert.Equal(1L, Scalar(c, "SELECT count(*) FROM hotspot_voucher_credentials;"));
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE hotspot_voucher_credentials SET Mode=1;"));
            Assert.Throws<SqliteException>(() => Execute(c, "DELETE FROM hotspot_voucher_credentials;"));
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT OR REPLACE INTO hotspot_voucher_credentials SELECT * FROM hotspot_voucher_credentials;"));
            using var copy = after.OpenRaw();
            c.BackupDatabase(copy);
        }
        HotspotVoucherCredentialStore.RequireEquivalentForRestore(file.Path, after.Path);
        Assert.Throws<InvalidOperationException>(() => HotspotVoucherCredentialStore.RequireEquivalentForRestore(file.Path, before.Path));
        if (scenario == "stale-intent")
        {
            using (var c = DatabaseStore.OpenExisting(file.Path)) Execute(c, "UPDATE plans SET Name='other';");
            Assert.Throws<InvalidOperationException>(() => store.Load(id));
        }
    }

    [Theory]
    [InlineData("password")]
    [InlineData("username-only")]
    [InlineData("concurrent")]
    [InlineData("missing-secret")]
    [InlineData("invalid-envelope")]
    [InlineData("stale-scope")]
    [InlineData("wrong-expected")]
    [InlineData("indeterminate")]
    [InlineData("migration")]
    [InlineData("restore")]
    [SupportedOSPlatform("windows")]
    public void HotspotClaimNeverRearmsAndRequiresCurrentUsableCredential(string scenario)
    {
        using var file = new TestFile();
        using var before = new TestFile();
        using var started = new TestFile();
        Guid id = SeedReservation(file.Path, BackendKind.Hotspot);
        Guid router;
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var db = Context(c)) router = db.Routers.Single().Id;
        EnrollIntentTarget(file.Path, router);
        var intent = new HotspotCreateIntentStore(file.Path).Prepare(id, "day");
        var credentials = new HotspotVoucherCredentialStore(file.Path);
        var journal = new HotspotCreateClaimStore(file.Path);
        Assert.Null(journal.Read(id));
        if (scenario == "missing-secret")
        {
            Assert.Null(journal.TryClaimForQualification(intent, "lab-server"));
            Assert.Null(journal.Read(id));
            return;
        }
        if (scenario == "invalid-envelope")
        {
            using var c = DatabaseStore.OpenExisting(file.Path);
            Execute(c, "INSERT INTO hotspot_voucher_credentials(ReservationId,Mode,Envelope) SELECT ReservationId,2,X'01' FROM hotspot_create_intents;");
            Assert.Throws<CryptographicException>(() => journal.TryClaimForQualification(intent, "lab-server"));
            Assert.Null(journal.Read(id));
            return;
        }
        bool usernameOnly = scenario == "username-only";
        if (usernameOnly) credentials.SaveUsernameOnly(id);
        else credentials.SavePassword(id, "synthetic"u8);
        if (scenario == "migration")
        {
            using (var c = DatabaseStore.OpenExisting(file.Path)) RecreateLegacyFixture(c, 30);
            using (var c = DatabaseStore.OpenExisting(file.Path))
                Assert.Equal((long)DatabaseStore.CurrentSchemaVersion, Scalar(c, "PRAGMA user_version;"));
            Assert.Null(journal.Read(id));
        }
        if (scenario == "stale-scope")
        {
            using (var c = DatabaseStore.OpenExisting(file.Path)) Execute(c, "UPDATE plans SET Name='other';");
            Assert.Throws<InvalidOperationException>(() => journal.TryClaimForQualification(intent, "lab-server"));
            Assert.Null(journal.Read(id));
            return;
        }
        if (scenario == "wrong-expected")
        {
            Assert.Throws<InvalidOperationException>(() => journal.TryClaimForQualification(intent with { ProfileName = "other" }, "lab-server"));
            Assert.Null(journal.Read(id));
            return;
        }
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var copy = before.OpenRaw()) c.BackupDatabase(copy);
        if (scenario == "concurrent")
        {
            int winners = 0;
            Parallel.For(0, 8, _ =>
            {
                using var lease = new HotspotCreateClaimStore(file.Path).TryClaimForQualification(intent, "lab-server");
                if (lease is not null) Interlocked.Increment(ref winners);
            });
            Assert.Equal(1, winners);
        }
        else
        {
            using var lease = journal.TryClaimForQualification(intent, "lab-server");
            Assert.NotNull(lease);
            Assert.Equal(usernameOnly, lease.UsernameOnly);
            Assert.Equal(usernameOnly ? Array.Empty<byte>() : "synthetic"u8.ToArray(), lease.Password.ToArray());
        }
        Assert.Equal(HotspotCreateClaimState.DispatchStarted, journal.Read(id));
        Assert.Null(new HotspotCreateClaimStore(file.Path).TryClaimForQualification(intent, "lab-server"));
        using (var c = DatabaseStore.OpenExisting(file.Path))
        {
            Assert.Throws<SqliteException>(() => Execute(c, "DELETE FROM hotspot_create_claims;"));
            Assert.Throws<SqliteException>(() => Execute(c, "INSERT OR REPLACE INTO hotspot_create_claims SELECT * FROM hotspot_create_claims;"));
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE hotspot_create_claims SET State=2;"));
            using var copy = started.OpenRaw();
            c.BackupDatabase(copy);
        }
        HotspotCreateClaimStore.RequireEquivalentForRestore(file.Path, started.Path);
        Assert.Throws<InvalidOperationException>(() => HotspotCreateClaimStore.RequireEquivalentForRestore(file.Path, before.Path));
        Assert.Throws<InvalidOperationException>(() => HotspotCreateClaimStore.RequireEquivalentForRestore(before.Path, file.Path));
        Assert.True(journal.TryMarkIndeterminate(id));
        Assert.False(journal.TryMarkIndeterminate(id));
        Assert.Equal(HotspotCreateClaimState.Indeterminate, journal.Read(id));
        Assert.Null(journal.TryClaimForQualification(intent, "lab-server"));
        Assert.Throws<InvalidOperationException>(() => HotspotCreateClaimStore.RequireEquivalentForRestore(file.Path, started.Path));
        using (var c = DatabaseStore.OpenExisting(file.Path))
            Assert.Throws<SqliteException>(() => Execute(c, "UPDATE hotspot_create_claims SET State=2;"));
    }

    private static Guid SeedUm7SecretIntent(string path)
    {
        Guid id = SeedReservation(path, BackendKind.UserManager7);
        Guid router;
        using (var c = DatabaseStore.Open(path))
        using (var db = Context(c)) router = db.Routers.Single().Id;
        EnrollIntentTarget(path, router);
        new UserManager7CreateIntentStore(path).Prepare(id, "day", "voucher");
        return id;
    }

    private static Guid SeedSecretIntent(string path)
    {
        Guid id = SeedReservation(path, BackendKind.UserManager6);
        var journal = new UserManager6CreateJournal(path);
        var entry = journal.Prepare(id, "admin");
        EnrollIntentTarget(path, entry.RouterId);
        journal.PrepareBoundIntent(id, "admin", "day");
        return id;
    }

    private static void EnrollIntentTarget(string path, Guid routerId)
    {
        using var ca = CreateEnrollmentCa();
        new RouterTargetStore(path).Enroll(routerId, "router.test", 8729, "router.test",
            new string('A',64), ca.RawData);
    }

    internal static Guid SeedReservation(string path, BackendKind kind)
    {
        using var c = DatabaseStore.Open(path);
        using var db = Context(c);
        var site = new Site { Name = "journal-site" };
        var router = new Router { SiteId = site.Id, Name = "journal-router" };
        var backend = new Backend { RouterId = router.Id, Kind = kind };
        var plan = new Plan { BackendId = backend.Id, Name = "day" };
        var batch = new VoucherBatch { BackendId = backend.Id, PlanId = plan.Id };
        var reservation = new VoucherReservation { BackendId = backend.Id, BatchId = batch.Id, Username = "001" };
        db.AddRange(site, router, backend, plan, batch, reservation);
        db.SaveChanges();
        return reservation.Id;
    }

    private static NetworkDbContext Context(SqliteConnection c) =>
        new(new DbContextOptionsBuilder<NetworkDbContext>().UseSqlite(c).Options);

    // Centralized synthetic legacy fixture construction. Keep the explicit schema
    // guard in sync with new migrations; never silently leave a newer table behind.
    internal static void RecreateLegacyFixture(SqliteConnection c, int version)
    {
        if (version is < 1 or > 41) throw new ArgumentOutOfRangeException(nameof(version));
        Assert.Equal(42, DatabaseStore.CurrentSchemaVersion);
        Assert.Equal((long)DatabaseStore.CurrentSchemaVersion, Scalar(c, "PRAGMA user_version;"));
        using var tx = c.BeginTransaction(deferred: false);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DROP TRIGGER pppoe_create_ack_no_late_receipt; DROP TABLE pppoe_create_observations;";
        if (version < 41) cmd.CommandText += " DROP TABLE pppoe_create_acknowledgements;";
        if (version < 40) cmd.CommandText += " DROP TABLE pppoe_create_claims;";
        if (version < 39) cmd.CommandText += " DROP TRIGGER pppoe_create_exclude_disable; DROP TRIGGER pppoe_create_backend_no_delete; DROP TRIGGER pppoe_create_backend_no_move; DROP TABLE pppoe_create_intents;";
        if (version < 38) cmd.CommandText += " DROP TRIGGER ordinary_api_binding_invalidate_update; DROP TRIGGER ordinary_api_binding_invalidate_delete; DROP TRIGGER ordinary_api_binding_invalidate_insert; DROP TABLE ordinary_api_credential_bindings;";
        if (version < 37) cmd.CommandText += " DROP TRIGGER ordinary_api_exclude_tls; DROP TRIGGER ordinary_api_journal_scope; DROP TABLE ordinary_api_targets;";
        if (version < 36) cmd.CommandText += " DROP TRIGGER pppoe_disable_backend_no_delete; DROP TRIGGER pppoe_disable_backend_no_move; DROP TABLE pppoe_disable_journal;";
        if (version < 35) cmd.CommandText += " DROP TRIGGER hotspot_recovery_no_ack; DROP TABLE hotspot_creation_recoveries;";
        if (version < 34) cmd.CommandText += " DROP TABLE hotspot_disabled_observations;";
        if (version < 33) cmd.CommandText += " DROP TRIGGER hotspot_claim_ack_no_uncertainty; DROP TABLE hotspot_create_acknowledgements;";
        if (version < 32) cmd.CommandText += " DROP TRIGGER hotspot_claim_requires_server; DROP TABLE hotspot_claim_servers;";
        if (version < 31) cmd.CommandText += " DROP TABLE hotspot_create_claims;";
        if (version < 30) cmd.CommandText += " DROP TABLE hotspot_voucher_credentials;";
        if (version < 29) cmd.CommandText += " DROP TRIGGER hotspot_intent_exclude_um6; DROP TRIGGER hotspot_intent_exclude_um7; DROP TABLE hotspot_create_intents;";
        if (version < 28) cmd.CommandText += " DROP TABLE um7_reviewed_activation_claims;";
        if (version < 27) cmd.CommandText += " DROP TABLE um7_review_challenges;";
        if (version < 26) cmd.CommandText += " DROP TABLE um7_activation_qualification_claims;";
        if (version < 25) cmd.CommandText += " DROP TABLE um7_activation_preparations;";
        if (version < 24) cmd.CommandText += " DROP TABLE um7_expected_individual_policies;";
        if (version < 23) cmd.CommandText += " DROP TABLE um7_expected_group_policies;";
        if (version < 22) cmd.CommandText += " DROP TABLE um7_expected_policies;";
        if (version < 21) cmd.CommandText += " DROP TRIGGER um7_link_recovery_exclude_ack; DROP TABLE um7_profile_link_recovery;";
        if (version < 20) cmd.CommandText += " DROP TABLE um7_profile_link_observations;";
        if (version < 19) cmd.CommandText += " DROP TRIGGER um7_link_ack_exclude_indeterminate; DROP TABLE um7_profile_link_acknowledgements;";
        if (version < 18) cmd.CommandText += " DROP TABLE um7_profile_link_claims;";
        if (version < 17) cmd.CommandText += " DROP TRIGGER um7_recovery_exclude_ack; DROP TABLE um7_recovery_evidence;";
        if (version < 16) cmd.CommandText += " DROP TABLE um7_disabled_observations;";
        if (version < 15) cmd.CommandText += " DROP TRIGGER um7_ack_exclude_indeterminate; DROP TABLE um7_create_acknowledgements;";
        if (version < 14) cmd.CommandText += " DROP TABLE um7_create_claims;";
        if (version < 13) cmd.CommandText += " DROP TABLE um7_voucher_secrets;";
        if (version < 12) cmd.CommandText += " DROP TRIGGER um7_intent_exclude_um6; DROP TABLE um7_create_intents;";
        if (version < 11) cmd.CommandText += " DROP TABLE um6_profile_link_journal;";
        if (version < 10) cmd.CommandText += " DROP TRIGGER um6_recovery_consistency_guard; DROP TABLE um6_recovery_evidence;";
        if (version < 9) cmd.CommandText += " DROP TABLE um6_create_evidence;";
        if (version < 8) cmd.CommandText += " DROP TABLE um6_voucher_secrets;";
        if (version < 7) cmd.CommandText += " DROP TABLE um6_create_intents;";
        if (version < 6) cmd.CommandText += " DROP TABLE router_targets;";
        if (version < 5) cmd.CommandText += " DROP TABLE um6_create_journal;";
        if (version < 4) cmd.CommandText += " DROP TABLE audit_events;";
        if (version < 3) cmd.CommandText += " DROP TABLE router_credentials;";
        if (version < 2) cmd.CommandText +=
            " DROP INDEX IX_voucher_batches_BackendId_PlanId; DROP INDEX IX_voucher_reservations_BackendId_BatchId;";
        cmd.CommandText += " PRAGMA user_version=" + version.ToString(System.Globalization.CultureInfo.InvariantCulture) + ";";
        cmd.ExecuteNonQuery();
        tx.Commit();

        cmd.Transaction = null;
        cmd.CommandText = "SELECT count(*) FROM sqlite_schema WHERE type='table' AND name NOT LIKE 'sqlite_%';";
        Assert.Equal(version == 41 ? 45L : version == 40 ? 44L : version == 39 ? 43L : version == 38 ? 42L : version == 37 ? 41L : version == 36 ? 40L : version == 35 ? 39L : version == 34 ? 38L : version == 33 ? 37L : version == 32 ? 36L : version == 31 ? 35L : version == 30 ? 34L : version == 29 ? 33L : version == 28 ? 32L : version == 27 ? 31L : version == 26 ? 30L : version == 25 ? 29L : version == 24 ? 28L : version == 23 ? 27L : version == 22 ? 26L : version == 21 ? 25L : version == 20 ? 24L : version == 19 ? 23L : version == 18 ? 22L : version == 17 ? 21L : version == 16 ? 20L : version == 15 ? 19L : version == 14 ? 18L : version == 13 ? 17L : version == 12 ? 16L : version == 11 ? 15L : version == 10 ? 14L : version == 9 ? 13L : version == 8 ? 12L : version == 7 ? 11L : version == 6 ? 10L : version == 5 ? 9L : version == 4 ? 8L : version == 3 ? 7L : 6L, (long)cmd.ExecuteScalar()!);
        Assert.Equal((long)version, Scalar(c, "PRAGMA user_version;"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    [InlineData(14)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(18)]
    [InlineData(19)]
    [InlineData(20)]
    [InlineData(21)]
    [InlineData(22)]
    [InlineData(23)]
    [InlineData(24)]
    [InlineData(25)]
    [InlineData(26)]
    [InlineData(27)]
    [InlineData(28)]
    [InlineData(29)]
    [InlineData(30)]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(33)]
    [InlineData(34)]
    [InlineData(35)]
    [InlineData(36)]
    [InlineData(37)]
    [InlineData(38)]
    [InlineData(39)]
    public void EveryLegacyFixtureHasOnlyItsOwnSchemaAndUpgrades(int version)
    {
        using var file = new TestFile();
        Guid id = SeedReservation(file.Path, BackendKind.UserManager6);
        using (var c = DatabaseStore.Open(file.Path)) RecreateLegacyFixture(c, version);
        using var upgraded = DatabaseStore.OpenExisting(file.Path);
        Assert.Equal((long)DatabaseStore.CurrentSchemaVersion, Scalar(upgraded, "PRAGMA user_version;"));
        Assert.Equal(1L, Scalar(upgraded, "SELECT count(*) FROM voucher_reservations;"));
        Assert.Equal(0L, Scalar(upgraded, "SELECT count(*) FROM um6_create_journal;"));
        Assert.Equal("001", new UserManager6CreateJournal(file.Path).Prepare(id, "admin").Username);
    }

    [Fact]
    public void ConflictingVersionFourJournalIsRejectedWithoutChangingExistingData()
    {
        using var file = new TestFile();
        Guid id = SeedReservation(file.Path, BackendKind.UserManager6);
        var journal = new UserManager6CreateJournal(file.Path);
        journal.Prepare(id, "admin");
        Assert.True(journal.TryBeginDispatch(id));
        using (var c = DatabaseStore.Open(file.Path)) Execute(c, "PRAGMA user_version=4;");
        Assert.Throws<SqliteException>(() => DatabaseStore.OpenExisting(file.Path));
        using var raw = file.OpenRaw();
        Assert.Equal(4L, Scalar(raw, "PRAGMA user_version;"));
        Assert.Equal(2L, Scalar(raw, "SELECT State FROM um6_create_journal;"));
        Assert.Equal("001", Scalar(raw, "SELECT Username FROM voucher_reservations;"));
        Assert.Equal("ok", Scalar(raw, "PRAGMA quick_check;"));
    }

    private static object Scalar(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar() ?? throw new InvalidOperationException("Expected a scalar.");
    }

    private static void Execute(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private sealed class TestFile : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("hadramout-db-test-");
        public string Path => System.IO.Path.Combine(directory.FullName, "test.db");
        public SqliteConnection OpenRaw()
        {
            var c = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path, Pooling = false, ForeignKeys = true }.ToString());
            c.Open();
            return c;
        }
        public void Dispose() => directory.Delete(recursive: true);
    }
}
