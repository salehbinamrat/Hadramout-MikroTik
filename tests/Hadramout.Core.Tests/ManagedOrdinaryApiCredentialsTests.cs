using System.Runtime.Versioning;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed partial class DatabaseDurabilityTests
{
    [Theory]
    [InlineData("save")]
    [InlineData("empty-password")]
    [InlineData("missing-target")]
    [InlineData("tls-only")]
    [InlineData("wrong-generation")]
    [InlineData("busy")]
    [InlineData("disposed")]
    [InlineData("cancelled")]
    [InlineData("empty-username")]
    [InlineData("oversized")]
    [InlineData("existing")]
    [InlineData("unavailable")]
    [SupportedOSPlatform("windows")]
    public void OrdinaryApiCredentialOptInIsBoundAndNeverOverwrites(string scenario)
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        string path = session.DatabasePath;
        Guid generation = session.Generation;
        Guid router = SeedPppoeJournalRouter(path);
        var targets = new ManagedOrdinaryApiTargets(session);
        if (scenario == "tls-only") EnrollIntentTarget(path, router);
        else if (scenario != "missing-target")
            Assert.True(targets.Enroll(generation, OrdinaryApiTargetContract.Create(router, "192.168.1.1")));
        var credentials = new ManagedOrdinaryApiCredentials(session);
        var raw = new RouterCredentialStore(path);
        byte[] user = scenario == "empty-username" ? [] : "synthetic-user"u8.ToArray();
        byte[] pass = scenario switch
        {
            "empty-password" => [],
            "oversized" => new byte[4097],
            _ => "synthetic-password"u8.ToArray()
        };
        using var cancel = new CancellationTokenSource();
        if (scenario == "cancelled") cancel.Cancel();
        if (scenario is "existing" or "unavailable")
        {
            raw.Save(router, "old-user"u8, "old-password"u8);
            if (scenario == "unavailable")
            {
                using var c = DatabaseStore.OpenExisting(path);
                Execute(c, "UPDATE router_credentials SET PasswordEnvelope=X'0102';");
            }
        }
        void Save() => credentials.SaveInitial(
            scenario == "wrong-generation" ? Guid.NewGuid() : generation, router, user, pass, cancel.Token);
        if (scenario is "save" or "empty-password")
        {
            Assert.Equal(RestoreCredentialState.Missing, credentials.ReadStatus(generation, router));
            Save();
            Assert.Equal(RestoreCredentialState.AvailableLocally, credentials.ReadStatus(generation, router));
            using var loaded = raw.LoadReadOnly(router);
            Assert.NotNull(loaded);
            Assert.True(loaded.Username.SequenceEqual(user));
            Assert.True(loaded.Password.SequenceEqual(pass));
            using var c = DatabaseStore.OpenExisting(path);
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT UsernameEnvelope, PasswordEnvelope FROM router_credentials;";
            using var r = cmd.ExecuteReader();
            Assert.True(r.Read());
            Assert.Equal(-1, r.GetFieldValue<byte[]>(0).AsSpan().IndexOf(user));
            if (pass.Length > 0) Assert.Equal(-1, r.GetFieldValue<byte[]>(1).AsSpan().IndexOf(pass));
        }
        else if (scenario == "busy")
        {
            using var lease = session.AcquireQualificationOperation(generation);
            Assert.Throws<InvalidOperationException>(Save);
            Assert.Throws<InvalidOperationException>(() => credentials.ReadStatus(generation, router));
        }
        else if (scenario == "disposed")
        {
            session.Dispose();
            Assert.Throws<ObjectDisposedException>(Save);
        }
        else if (scenario == "cancelled") Assert.ThrowsAny<OperationCanceledException>(Save);
        else if (scenario is "empty-username" or "oversized") Assert.ThrowsAny<ArgumentException>(Save);
        else Assert.Throws<InvalidOperationException>(Save);

        if (scenario == "existing")
        {
            using var loaded = raw.LoadReadOnly(router);
            Assert.NotNull(loaded);
            Assert.True(loaded.Username.SequenceEqual("old-user"u8));
            Assert.True(loaded.Password.SequenceEqual("old-password"u8));
        }
        else if (scenario == "unavailable")
            Assert.Equal(RestoreCredentialState.Unavailable, credentials.ReadStatus(generation, router));
        else if (scenario is not ("save" or "empty-password"))
            Assert.Null(raw.LoadReadOnly(router));
        if (scenario != "disposed")
        {
            using var released = session.AcquireQualificationOperation(generation);
        }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void OrdinaryApiCredentialStatusDoesNotExposeOtherRouterOrCreateRecords()
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        var targets = new ManagedOrdinaryApiTargets(session);
        var credentials = new ManagedOrdinaryApiCredentials(session);
        Guid first = SeedPppoeJournalRouter(session.DatabasePath);
        Guid second = SeedPppoeJournalRouter(session.DatabasePath);
        Assert.True(targets.Enroll(session.Generation, OrdinaryApiTargetContract.Create(first, "192.168.1.1")));
        Assert.True(targets.Enroll(session.Generation, OrdinaryApiTargetContract.Create(second, "192.168.1.2")));
        credentials.SaveInitial(session.Generation, first, "user"u8, "pass"u8);
        Assert.Equal(RestoreCredentialState.Missing, credentials.ReadStatus(session.Generation, second));
        Assert.Equal(RestoreCredentialState.AvailableLocally, credentials.ReadStatus(session.Generation, first));
        Assert.Null(new RouterCredentialStore(session.DatabasePath).LoadReadOnly(second));
        Assert.Throws<InvalidOperationException>(() => credentials.ReadStatus(session.Generation, Guid.NewGuid()));
    }
}
