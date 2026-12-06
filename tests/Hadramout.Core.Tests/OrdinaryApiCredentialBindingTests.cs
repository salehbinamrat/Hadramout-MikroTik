using System.Runtime.Versioning;
using System.Security.Cryptography;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed partial class DatabaseDurabilityTests
{
    [Theory]
    [InlineData("initial")]
    [InlineData("legacy")]
    [InlineData("wrong-secret")]
    [InlineData("wrong-target")]
    [InlineData("changed")]
    [InlineData("removed")]
    [InlineData("recovery")]
    [InlineData("tampered-proof")]
    [InlineData("cancelled")]
    [SupportedOSPlatform("windows")]
    public void OrdinaryApiCredentialBindingRequiresExplicitExactEvidence(string scenario)
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        string path = session.DatabasePath;
        Guid generation = session.Generation;
        Guid router = SeedPppoeJournalRouter(path);
        var target = OrdinaryApiTargetContract.Create(router, "192.168.1.1");
        Assert.True(new ManagedOrdinaryApiTargets(session).Enroll(generation, target));
        var service = new ManagedOrdinaryApiCredentials(session);
        var raw = new RouterCredentialStore(path);
        byte[] user = "synthetic-user"u8.ToArray(), pass = "synthetic-pass"u8.ToArray();
        Assert.False(service.HasBinding(generation, target));
        if (scenario is "legacy" or "wrong-secret" or "wrong-target" or "cancelled")
        {
            raw.Save(router, user, pass);
            using (var c = DatabaseStore.OpenExisting(path))
                RecreateLegacyFixture(c, 37);
            using (var c = DatabaseStore.OpenExisting(path))
                Assert.Equal(38L, Scalar(c, "PRAGMA user_version;"));
            Assert.False(service.HasBinding(generation, target));
            using var cancel = new CancellationTokenSource();
            if (scenario == "cancelled") cancel.Cancel();
            if (scenario == "legacy")
                service.ConfirmExisting(generation, target, user, pass);
            else if (scenario == "wrong-secret")
                Assert.Throws<InvalidOperationException>(() =>
                    service.ConfirmExisting(generation, target, user, "wrong"u8));
            else if (scenario == "wrong-target")
                Assert.Throws<InvalidOperationException>(() => service.ConfirmExisting(generation,
                    OrdinaryApiTargetContract.Create(router, "192.168.1.2"), user, pass));
            else Assert.ThrowsAny<OperationCanceledException>(() =>
                service.ConfirmExisting(generation, target, user, pass, cancel.Token));
            using var loaded = raw.LoadReadOnly(router);
            Assert.NotNull(loaded);
            Assert.True(loaded.Username.SequenceEqual(user));
            Assert.True(loaded.Password.SequenceEqual(pass));
        }
        else
        {
            service.SaveInitial(generation, router, user, pass);
            Assert.True(service.HasBinding(generation, target));
            if (scenario == "changed") raw.Save(router, user, pass);
            else if (scenario == "removed") Assert.True(raw.Remove(router));
            else if (scenario == "recovery")
            {
                using (var c = DatabaseStore.OpenExisting(path))
                    Execute(c, "UPDATE router_credentials SET PasswordEnvelope=X'0102';");
                Assert.False(service.HasBinding(generation, target));
                service.ReenterUnavailable(generation, target, user, pass);
            }
            else if (scenario == "tampered-proof")
            {
                using var c = DatabaseStore.OpenExisting(path);
                Execute(c, "UPDATE ordinary_api_credential_bindings SET Proof=X'0102';");
            }
        }
        Assert.Equal(scenario is "initial" or "legacy" or "recovery", service.HasBinding(generation, target));
        using var released = session.AcquireQualificationOperation(generation);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void OrdinaryApiCredentialBindingRollbackRetainsNoProofWithoutCredential()
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        string path = session.DatabasePath;
        Guid router = SeedPppoeJournalRouter(path);
        var target = OrdinaryApiTargetContract.Create(router, "192.168.1.1");
        Assert.True(new ManagedOrdinaryApiTargets(session).Enroll(session.Generation, target));
        var service = new ManagedOrdinaryApiCredentials(session);
        using (var c = DatabaseStore.OpenExisting(path))
            Execute(c, """
                CREATE TRIGGER synthetic_binding_failure BEFORE INSERT ON ordinary_api_credential_bindings
                BEGIN SELECT RAISE(ABORT,'synthetic binding failure'); END;
                """);
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() =>
            service.SaveInitial(session.Generation, router, "user"u8, "pass"u8));
        Assert.False(service.HasBinding(session.Generation, target));
        Assert.Null(new RouterCredentialStore(path).LoadReadOnly(router));
        using (var c = DatabaseStore.OpenExisting(path))
            Execute(c, "DROP TRIGGER synthetic_binding_failure;");
        service.SaveInitial(session.Generation, router, "user"u8, "pass"u8);
        Assert.True(service.HasBinding(session.Generation, target));
    }
}
