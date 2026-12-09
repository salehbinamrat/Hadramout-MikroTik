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
    [InlineData("invalid-password")]
    [InlineData("intent-ignored")]
    [InlineData("secret-aborted")]
    [InlineData("secret-ignored")]
    [SupportedOSPlatform("windows")]
    public void Um7IntentAndPasswordCommitOrRollbackTogether(string scenario)
    {
        using var file = new TestFile();
        var id = SeedReservation(file.Path, BackendKind.UserManager7);
        Guid router;
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var db = Context(c)) router = db.Routers.Single().Id;
        if (scenario != "missing-target")
            EnrollIntentTarget(file.Path, router);

        using (var c = DatabaseStore.OpenExisting(file.Path))
        {
            if (scenario == "intent-ignored")
                Execute(c, """
                    CREATE TRIGGER test_ignore_um7_intent BEFORE INSERT ON um7_create_intents
                    BEGIN SELECT RAISE(IGNORE); END;
                    """);
            else if (scenario == "secret-aborted")
                Execute(c, """
                    CREATE TRIGGER test_abort_um7_secret BEFORE INSERT ON um7_voucher_secrets
                    BEGIN SELECT RAISE(ABORT, 'synthetic fault'); END;
                    """);
            else if (scenario == "secret-ignored")
                Execute(c, """
                    CREATE TRIGGER test_ignore_um7_secret BEFORE INSERT ON um7_voucher_secrets
                    BEGIN SELECT RAISE(IGNORE); END;
                    """);
        }

        var intents = new UserManager7CreateIntentStore(file.Path);
        var secrets = new UserManager7VoucherSecretStore(file.Path);
        bool success = scenario == "success";
        if (success)
        {
            var expected = intents.PrepareWithPassword(id, "day", "lab", "synthetic"u8);
            Assert.Equal(id, expected.ReservationId);
            Assert.Equal(router, expected.RouterId);
            Assert.Equal("day", expected.ProfileName);
            Assert.Equal("lab", expected.GroupName);
            Assert.Throws<SqliteException>(() => intents.PrepareWithPassword(id, "day", "lab", "other"u8));
            Assert.Equal(expected, intents.Read(id));
            using var saved = secrets.Load(id);
            Assert.NotNull(saved);
            Assert.True(saved.Password.Span.SequenceEqual("synthetic"u8));
        }
        else
        {
            if (scenario == "invalid-password")
                Assert.Throws<ArgumentException>(() => intents.PrepareWithPassword(id, "day", "lab", [0]));
            else if (scenario == "secret-aborted")
                Assert.Throws<SqliteException>(() => intents.PrepareWithPassword(id, "day", "lab", "synthetic"u8));
            else
                Assert.Throws<InvalidOperationException>(() => intents.PrepareWithPassword(id, "day", "lab", "synthetic"u8));
            Assert.Null(intents.Read(id));
            Assert.Null(secrets.Load(id));
        }
        using var connection = DatabaseStore.OpenExisting(file.Path);
        Assert.Equal(1L, Scalar(connection, "SELECT count(*) FROM voucher_reservations;"));
        Assert.Equal(success ? 1L : 0L, Scalar(connection, "SELECT count(*) FROM um7_create_intents;"));
        Assert.Equal(success ? 1L : 0L, Scalar(connection, "SELECT count(*) FROM um7_voucher_secrets;"));
        Assert.Equal(0L, Scalar(connection, "SELECT count(*) FROM um7_create_claims;"));
    }
}
