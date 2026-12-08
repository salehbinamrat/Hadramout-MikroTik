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
    [InlineData("invalid-password")]
    [InlineData("sql-abort")]
    [InlineData("sql-ignore")]
    [SupportedOSPlatform("windows")]
    public void HotspotIntentAndPasswordCommitOrRollbackTogether(string scenario)
    {
        using var file = new TestFile();
        var id = SeedReservation(file.Path, BackendKind.Hotspot);
        Guid router;
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var db = Context(c)) router = db.Routers.Single().Id;
        EnrollIntentTarget(file.Path, router);
        var intents = new HotspotCreateIntentStore(file.Path);
        var credentials = new HotspotVoucherCredentialStore(file.Path);
        if (scenario is "sql-abort" or "sql-ignore")
        {
            using var c = DatabaseStore.OpenExisting(file.Path);
            Execute(c, scenario == "sql-abort" ? """
                CREATE TRIGGER test_block_hotspot_secret BEFORE INSERT ON hotspot_voucher_credentials
                BEGIN SELECT RAISE(ABORT, 'synthetic fault'); END;
                """ : """
                CREATE TRIGGER test_block_hotspot_secret BEFORE INSERT ON hotspot_voucher_credentials
                BEGIN SELECT RAISE(IGNORE); END;
                """);
        }

        if (scenario == "success")
        {
            var prepared = intents.PrepareWithPassword(id, "day", "synthetic"u8);
            Assert.Equal(prepared, intents.Read(id));
            using var lease = credentials.Load(id);
            Assert.NotNull(lease);
            Assert.False(lease.UsernameOnly);
            Assert.Equal("synthetic"u8.ToArray(), lease.Password.ToArray());
            Assert.Throws<SqliteException>(() => intents.PrepareWithPassword(id, "day", "other"u8));
        }
        else
        {
            if (scenario == "invalid-password")
                Assert.Throws<ArgumentException>(() => intents.PrepareWithPassword(id, "day", []));
            else if (scenario == "sql-abort")
                Assert.Throws<SqliteException>(() => intents.PrepareWithPassword(id, "day", "synthetic"u8));
            else
                Assert.Throws<InvalidOperationException>(() => intents.PrepareWithPassword(id, "day", "synthetic"u8));
            Assert.Null(intents.Read(id));
            Assert.Null(credentials.Load(id));
        }
        using var connection = DatabaseStore.OpenExisting(file.Path);
        Assert.Equal(1L, Scalar(connection, "SELECT count(*) FROM voucher_reservations;"));
        Assert.Equal(scenario == "success" ? 1L : 0L,
            Scalar(connection, "SELECT count(*) FROM hotspot_voucher_credentials;"));
    }
}
