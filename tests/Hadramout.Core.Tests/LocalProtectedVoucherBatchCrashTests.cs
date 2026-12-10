using System.Diagnostics;
using System.Runtime.Versioning;
using Hadramout.Core;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed partial class DatabaseDurabilityTests
{
    private const string CrashRootVariable = "HADRAMOUT_TEST_P23_CRASH_ROOT";
    private const string CrashTokenVariable = "HADRAMOUT_TEST_P23_CRASH_TOKEN";
    private const int CrashCheckpoint = 50;
    private const int CrashBatchSize = 100;

    [Fact]
    [SupportedOSPlatform("windows")]
    public void ProtectedLocalBatchSurvivesAbruptProcessExit()
    {
        // Child VSTest runs only this fact. It never opens the normal application
        // data directory and kills only its own test host, not the parent runner.
        if (Environment.GetEnvironmentVariable(CrashRootVariable) is { } childRoot)
        {
            RunProtectedCrashChild(childRoot);
            throw new InvalidOperationException("The crash child unexpectedly returned.");
        }

        foreach (var kind in new[] { BackendKind.Hotspot, BackendKind.UserManager6, BackendKind.UserManager7 })
        {
            using var file = new TestFile();
            string root = Path.GetDirectoryName(file.Path)!;
            Guid generation;
            Guid batch;
            Dictionary<Guid, string> before;
            using (var session = ManagedDatabase.OpenSession(root))
            {
                generation = session.Generation;
                var (router, _) = SeedLocalAdminRouters(session);
                var plan = LocalWorkspaceAdministration.CreatePlan(session, generation, router, kind, "crash-plan");
                var row = Assert.Single(LocalWorkspaceCatalog.Read(session, generation, false));
                batch = LocalWorkspaceAdministration.CreateEmptyBatch(session, generation, router, row.BackendId, plan);
                EnrollIntentTarget(session.DatabasePath, router);
                Assert.Equal(CrashBatchSize, PrepareProtectedTestBatch(session, row, kind, batch,
                    new(VoucherLoginMode.Identical, VoucherAlphabet.Digits, 12), CrashBatchSize));
                using var c = DatabaseStore.OpenExisting(session.DatabasePath);
                using var db = Context(c);
                before = db.Reservations.ToDictionary(x => x.Id, x => x.Username);
                Assert.Equal(CrashBatchSize, before.Count);
            }

            string token = Guid.NewGuid().ToString("N");
            File.WriteAllText(Path.Combine(root, "crash-request"), token);
            string checkpoint = Path.Combine(root, "crash-checkpoint");
            var start = new ProcessStartInfo
            {
                FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            start.ArgumentList.Add("vstest");
            start.ArgumentList.Add(typeof(DatabaseDurabilityTests).Assembly.Location);
            start.ArgumentList.Add("/TestCaseFilter:FullyQualifiedName=Hadramout.Core.Tests.DatabaseDurabilityTests.ProtectedLocalBatchSurvivesAbruptProcessExit");
            start.Environment[CrashRootVariable] = root;
            start.Environment[CrashTokenVariable] = token;
            using (var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start isolated crash test host."))
            {
                try
                {
                    Assert.True(child.WaitForExit(120_000), $"Crash test timed out for {kind}.");
                    Assert.NotEqual(0, child.ExitCode);
                    Assert.True(File.Exists(checkpoint), $"Child did not reach the uncommitted transaction checkpoint for {kind}.");
                    Assert.Equal(token + ":50", File.ReadAllText(checkpoint));
                }
                finally
                {
                    if (!child.HasExited)
                    {
                        child.Kill(entireProcessTree: true);
                        child.WaitForExit();
                    }
                }
            }

            using var reopened = ManagedDatabase.OpenSession(root);
            Assert.Equal(generation, reopened.Generation);
            Assert.Equal((long)CrashBatchSize, LocalWorkspaceInventory.Read(reopened, generation).ReservedNames);
            using var check = DatabaseStore.OpenExisting(reopened.DatabasePath);
            using var current = Context(check);
            using (var integrity = check.CreateCommand())
            {
                integrity.CommandText = "PRAGMA integrity_check;";
                Assert.Equal("ok", (string?)integrity.ExecuteScalar());
            }
            using (var foreignKeys = check.CreateCommand())
            {
                foreignKeys.CommandText = "PRAGMA foreign_key_check;";
                using var reader = foreignKeys.ExecuteReader();
                Assert.False(reader.Read());
            }
            var after = current.Reservations.ToArray();
            Assert.Equal(CrashBatchSize, after.Length);
            Assert.Equal(CrashBatchSize, after.Select(x => x.Username).Distinct(StringComparer.Ordinal).Count());
            Assert.All(after, x =>
            {
                Assert.Equal(batch, x.BatchId);
                Assert.True(before.TryGetValue(x.Id, out var previous));
                Assert.Equal(previous, x.Username);
                switch (kind)
                {
                    case BackendKind.Hotspot:
                        using (var secret = new HotspotVoucherCredentialStore(reopened.DatabasePath).Load(x.Id))
                        {
                            Assert.NotNull(secret);
                            AssertProtectedBatchPassword(VoucherLoginMode.Identical, x.Username, secret.Password.Span);
                        }
                        break;
                    case BackendKind.UserManager6:
                        using (var secret = new UserManager6VoucherSecretStore(reopened.DatabasePath).Load(x.Id))
                        {
                            Assert.NotNull(secret);
                            AssertProtectedBatchPassword(VoucherLoginMode.Identical, x.Username, secret.Password.Span);
                        }
                        break;
                    case BackendKind.UserManager7:
                        using (var secret = new UserManager7VoucherSecretStore(reopened.DatabasePath).Load(x.Id))
                        {
                            Assert.NotNull(secret);
                            AssertProtectedBatchPassword(VoucherLoginMode.Identical, x.Username, secret.Password.Span);
                        }
                        break;
                }
            });
            long hs = kind == BackendKind.Hotspot ? CrashBatchSize : 0;
            long um6 = kind == BackendKind.UserManager6 ? CrashBatchSize : 0;
            long um7 = kind == BackendKind.UserManager7 ? CrashBatchSize : 0;
            Assert.Equal(hs, Scalar(check, "SELECT count(*) FROM hotspot_create_intents;"));
            Assert.Equal(hs, Scalar(check, "SELECT count(*) FROM hotspot_voucher_credentials;"));
            Assert.Equal(um6, Scalar(check, "SELECT count(*) FROM um6_create_intents;"));
            Assert.Equal(um6, Scalar(check, "SELECT count(*) FROM um6_voucher_secrets;"));
            Assert.Equal(um6, Scalar(check, "SELECT count(*) FROM um6_create_journal;"));
            Assert.Equal(0L, Scalar(check, $"SELECT count(*) FROM um6_create_journal WHERE State <> {(int)UserManager6CreateState.Prepared};"));
            Assert.Equal(um7, Scalar(check, "SELECT count(*) FROM um7_create_intents;"));
            Assert.Equal(um7, Scalar(check, "SELECT count(*) FROM um7_voucher_secrets;"));
            Assert.Equal(0L, Scalar(check, "SELECT count(*) FROM hotspot_create_claims;"));
            Assert.Equal(0L, Scalar(check, "SELECT count(*) FROM um7_create_claims;"));
        }
    }

    [SupportedOSPlatform("windows")]
    private static void RunProtectedCrashChild(string root)
    {
        string token = Environment.GetEnvironmentVariable(CrashTokenVariable)
            ?? throw new InvalidOperationException("Missing synthetic crash token.");
        Assert.True(Guid.TryParseExact(token, "N", out _));
        Assert.StartsWith("hadramout-db-test-", Path.GetFileName(root));
        Assert.Equal(token, File.ReadAllText(Path.Combine(root, "crash-request")));
        using var session = ManagedDatabase.OpenSession(root);
        var row = Assert.Single(LocalWorkspaceCatalog.Read(session, session.Generation, true));
        var kind = Enum.Parse<BackendKind>(row.Backend);
        Guid batch;
        using (var c = DatabaseStore.OpenExisting(session.DatabasePath))
        using (var db = Context(c))
            batch = Assert.Single(db.Reservations.Select(x => x.BatchId).Distinct());
        var scope = new VoucherNameScope(row.RouterId, row.BackendId, kind, row.PlanId, batch);
        new ManagedVoucherNameReservation(session).PrepareProtectedBatch(session.Generation, scope,
            CrashBatchSize, new(VoucherLoginMode.Different, VoucherAlphabet.Digits, 12, VoucherAlphabet.UppercaseAlphanumeric, 14),
            "day", kind == BackendKind.UserManager7 ? "lab" : null,
            kind == BackendKind.UserManager6 ? "customer" : null,
            kind == BackendKind.UserManager6 ? "owner" : null, CancellationToken.None,
            afterPreparedRow: count =>
            {
                if (count != CrashCheckpoint) return;
                // Signal only after 50 rows and their protected intents are inserted
                // in the same still-uncommitted transaction. No managed disposal.
                File.WriteAllText(Path.Combine(root, "crash-checkpoint"), token + ":50");
                Process.GetCurrentProcess().Kill();
                Thread.Sleep(Timeout.Infinite);
            });
    }
}
