using System.Runtime.Versioning;
using Hadramout.Core;
using Hadramout.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed partial class DatabaseDurabilityTests
{
    [Theory]
    [InlineData("success")]
    [InlineData("missing-target")]
    [InlineData("wrong-backend")]
    [InlineData("invalid-password")]
    [InlineData("journal-ignored")]
    [InlineData("intent-ignored")]
    [InlineData("secret-aborted")]
    [InlineData("secret-ignored")]
    [SupportedOSPlatform("windows")]
    public void Um6JournalIntentAndPasswordCommitOrRollbackTogether(string scenario)
    {
        using var file = new TestFile();
        var id = SeedReservation(file.Path, scenario == "wrong-backend"
            ? BackendKind.UserManager7 : BackendKind.UserManager6);
        Guid router;
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var db = Context(c)) router = db.Routers.Single().Id;
        if (scenario != "missing-target")
            EnrollIntentTarget(file.Path, router);

        var trigger = scenario switch
        {
            "journal-ignored" => """
                CREATE TRIGGER test_ignore_um6_journal BEFORE INSERT ON um6_create_journal
                BEGIN SELECT RAISE(IGNORE); END;
                """,
            "intent-ignored" => """
                CREATE TRIGGER test_ignore_um6_intent BEFORE INSERT ON um6_create_intents
                BEGIN SELECT RAISE(IGNORE); END;
                """,
            "secret-aborted" => """
                CREATE TRIGGER test_abort_um6_secret BEFORE INSERT ON um6_voucher_secrets
                BEGIN SELECT RAISE(ABORT, 'synthetic fault'); END;
                """,
            "secret-ignored" => """
                CREATE TRIGGER test_ignore_um6_secret BEFORE INSERT ON um6_voucher_secrets
                BEGIN SELECT RAISE(IGNORE); END;
                """,
            _ => null
        };
        if (trigger is not null)
        {
            using var c = DatabaseStore.OpenExisting(file.Path);
            Execute(c, trigger);
        }

        var journal = new UserManager6CreateJournal(file.Path);
        var secrets = new UserManager6VoucherSecretStore(file.Path);
        bool success = scenario == "success";
        if (success)
        {
            var entry = journal.PrepareWithPassword(id, "customer", "owner", "day", "synthetic"u8);
            Assert.Equal(id, entry.ReservationId);
            Assert.Equal(router, entry.RouterId);
            Assert.Equal(UserManager6CreateState.Prepared, entry.State);
            Assert.Throws<SqliteException>(() => journal.PrepareWithPassword(id, "other", "other", "day", "other"u8));
            Assert.Equal(entry, journal.Read(id));
            var bound = journal.ReadPreparedPreflightScope(id);
            Assert.Equal("customer", bound.Customer);
            Assert.Equal("owner", bound.ProfileOwner);
            Assert.Equal("day", bound.ProfileName);
            Assert.Equal(entry.Username, bound.Username);
            using var secret = secrets.Load(id);
            Assert.NotNull(secret);
            Assert.True(secret.Password.Span.SequenceEqual("synthetic"u8));
        }
        else
        {
            if (scenario == "invalid-password")
                Assert.Throws<ArgumentException>(() => journal.PrepareWithPassword(id, "customer", "owner", "day", [0]));
            else if (scenario == "secret-aborted")
                Assert.Throws<SqliteException>(() => journal.PrepareWithPassword(id, "customer", "owner", "day", "synthetic"u8));
            else
                Assert.Throws<InvalidOperationException>(() => journal.PrepareWithPassword(id, "customer", "owner", "day", "synthetic"u8));
            Assert.Null(journal.Read(id));
            Assert.Null(journal.ReadBoundIntent(id));
            Assert.Null(secrets.Load(id));
        }

        using var connection = DatabaseStore.OpenExisting(file.Path);
        Assert.Equal(1L, Scalar(connection, "SELECT count(*) FROM voucher_reservations;"));
        Assert.Equal(success ? 1L : 0L, Scalar(connection, "SELECT count(*) FROM um6_create_journal;"));
        Assert.Equal(success ? 1L : 0L, Scalar(connection, "SELECT count(*) FROM um6_create_intents;"));
        Assert.Equal(success ? 1L : 0L, Scalar(connection, "SELECT count(*) FROM um6_voucher_secrets;"));
        Assert.Equal(0L, Scalar(connection, "SELECT count(*) FROM um7_create_intents;"));
    }
}
