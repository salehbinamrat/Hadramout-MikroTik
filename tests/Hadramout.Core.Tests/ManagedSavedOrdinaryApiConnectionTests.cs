using System.Runtime.Versioning;
using System.Security.Authentication;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed partial class DatabaseDurabilityTests
{
    [Theory]
    [InlineData("v6")]
    [InlineData("v7")]
    [InlineData("unsupported")]
    [InlineData("missing-target")]
    [InlineData("missing-credential")]
    [InlineData("unbound")]
    [InlineData("wrong-host")]
    [InlineData("wrong-port")]
    [InlineData("wrong-generation")]
    [InlineData("busy")]
    [InlineData("disposed")]
    [InlineData("cancelled")]
    [InlineData("tampered-proof")]
    [InlineData("changed-credential")]
    [InlineData("authentication")]
    [InlineData("timeout")]
    [InlineData("drift-during-read")]
    [InlineData("rebound-during-read")]
    [InlineData("cancel-during-read")]
    [SupportedOSPlatform("windows")]
    public async Task BoundSavedOrdinaryApiCheckUsesOnlyExplicitCurrentReceipt(string scenario)
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        string path = session.DatabasePath;
        Guid generation = session.Generation;
        Guid router = SeedPppoeJournalRouter(path);
        var target = OrdinaryApiTargetContract.Create(router, "192.168.1.1");
        var credentials = new ManagedOrdinaryApiCredentials(session);
        var raw = new RouterCredentialStore(path);
        if (scenario != "missing-target")
            Assert.True(new ManagedOrdinaryApiTargets(session).Enroll(generation, target));
        if (scenario == "unbound") raw.Save(router, "synthetic-user"u8, "synthetic-pass"u8);
        else if (scenario is not ("missing-target" or "missing-credential"))
            credentials.SaveInitial(generation, router, "synthetic-user"u8, "synthetic-pass"u8);
        if (scenario == "changed-credential") raw.Save(router, "other-user"u8, "other-pass"u8);
        if (scenario == "tampered-proof")
        {
            using var c = DatabaseStore.OpenExisting(path);
            Execute(c, "UPDATE ordinary_api_credential_bindings SET Proof=X'0102';");
        }
        using var cancel = new CancellationTokenSource();
        if (scenario == "cancelled") cancel.Cancel();
        int calls = 0;
        ReadOnlyMemory<byte> capturedUser = default, capturedPass = default;
        var result = new RouterConnectionResult(scenario == "v6" ? "6.49.23" :
            scenario == "unsupported" ? "5.26" : "7.21.1", scenario != "unsupported");
        var service = new ManagedOrdinaryApiConnection(session, (host, port, u, p, token, progress) =>
        {
            calls++;
            Assert.Equal(target.Host, host);
            Assert.Equal(target.Port, port);
            Assert.True(u.Span.SequenceEqual("synthetic-user"u8));
            Assert.True(p.Span.SequenceEqual("synthetic-pass"u8));
            capturedUser = u;
            capturedPass = p;
            Assert.Throws<InvalidOperationException>(() => session.AcquireQualificationOperation(generation));
            if (scenario == "authentication") throw new AuthenticationException("synthetic");
            if (scenario == "timeout") throw new TimeoutException("synthetic");
            if (scenario == "drift-during-read") raw.Remove(router);
            if (scenario == "rebound-during-read")
            {
                raw.Save(router, "synthetic-user"u8, "synthetic-pass"u8);
                // Synthetic out-of-band writer bypasses the cooperative generation gate.
                // Even an equally valid new receipt must invalidate the in-flight result.
                using var c = DatabaseStore.OpenExisting(path);
                using var tx = c.BeginTransaction(deferred: false);
                OrdinaryApiCredentialBinding.Confirm(c, tx, target, "synthetic-user"u8, "synthetic-pass"u8);
                tx.Commit();
            }
            if (scenario == "cancel-during-read") cancel.Cancel();
            return Task.FromResult(result);
        });
        var selected = scenario switch
        {
            "wrong-host" => OrdinaryApiTargetContract.Create(router, "192.168.1.2"),
            "wrong-port" => OrdinaryApiTargetContract.Create(router, target.Host, 9000),
            _ => target
        };
        Task<RouterConnectionResult> Check() => service.CheckSavedAsync(
            scenario == "wrong-generation" ? Guid.NewGuid() : generation, selected, cancel.Token);

        if (scenario is "v6" or "v7" or "unsupported") Assert.Equal(result, await Check());
        else if (scenario == "busy")
        {
            using var lease = session.AcquireQualificationOperation(generation);
            await Assert.ThrowsAsync<InvalidOperationException>(Check);
        }
        else if (scenario == "disposed")
        {
            session.Dispose();
            await Assert.ThrowsAsync<ObjectDisposedException>(Check);
        }
        else if (scenario is "cancelled" or "cancel-during-read")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(Check);
        else if (scenario == "authentication") await Assert.ThrowsAsync<AuthenticationException>(Check);
        else if (scenario == "timeout") await Assert.ThrowsAsync<TimeoutException>(Check);
        else await Assert.ThrowsAsync<InvalidOperationException>(Check);
        bool called = scenario is "v6" or "v7" or "unsupported" or "authentication" or "timeout"
            or "drift-during-read" or "rebound-during-read" or "cancel-during-read";
        Assert.Equal(called ? 1 : 0, calls);
        if (called)
        {
            Assert.All(capturedUser.ToArray(), b => Assert.Equal((byte)0, b));
            Assert.All(capturedPass.ToArray(), b => Assert.Equal((byte)0, b));
        }
        if (scenario != "disposed")
        {
            using var released = session.AcquireQualificationOperation(generation);
        }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task BoundSavedOrdinaryApiCheckHoldsGenerationUntilStreamAndSecretCleanup()
    {
        using var file = new TestFile();
        string root = Path.GetDirectoryName(file.Path)!;
        using var session = ManagedDatabase.OpenSession(root);
        Guid generation = session.Generation;
        var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(session.DatabasePath), "192.168.1.1");
        Assert.True(new ManagedOrdinaryApiTargets(session).Enroll(generation, target));
        new ManagedOrdinaryApiCredentials(session).SaveInitial(generation, target.RouterId,
            "synthetic-user"u8, "synthetic-pass"u8);
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ReadOnlyMemory<byte> captured = default;
        var service = new ManagedOrdinaryApiConnection(session, async (h, port, u, p, token, progress) =>
        {
            captured = p;
            entered.SetResult(true);
            await release.Task;
            return new RouterConnectionResult("7.21.1", true);
        });
        var pending = service.CheckSavedAsync(generation, target);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            session.Dispose();
            Assert.ThrowsAny<IOException>(() => ManagedDatabase.OpenSession(root));
            Assert.True(captured.Span.SequenceEqual("synthetic-pass"u8));
        }
        finally { release.TrySetResult(true); }
        Assert.Equal("7.21.1", (await pending).Version);
        Assert.All(captured.ToArray(), b => Assert.Equal((byte)0, b));
        using var reopened = ManagedDatabase.OpenSession(root);
        Assert.Equal(generation, reopened.Generation);
        Assert.True(new ManagedOrdinaryApiCredentials(reopened).HasBinding(generation, target));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("unbound")]
    [InlineData("changed")]
    [InlineData("wrong-endpoint")]
    [SupportedOSPlatform("windows")]
    public async Task BoundSavedPppoeReadsRejectInvalidBindingBeforeNetwork(string scenario)
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        Guid router = SeedPppoeJournalRouter(session.DatabasePath);
        var target = OrdinaryApiTargetContract.Create(router, "192.168.1.1");
        Assert.True(new ManagedOrdinaryApiTargets(session).Enroll(session.Generation, target));
        var raw = new RouterCredentialStore(session.DatabasePath);
        if (scenario == "unbound") raw.Save(router, "synthetic-user"u8, "synthetic-pass"u8);
        else if (scenario is "changed" or "wrong-endpoint")
        {
            new ManagedOrdinaryApiCredentials(session).SaveInitial(session.Generation, router,
                "synthetic-user"u8, "synthetic-pass"u8);
            if (scenario == "changed") raw.Save(router, "different-user"u8, "different-pass"u8);
        }
        var selected = scenario == "wrong-endpoint"
            ? OrdinaryApiTargetContract.Create(router, "192.168.1.2") : target;
        var service = new ManagedOrdinaryApiConnection(session);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ReviewSavedAccountAsync(session.Generation, selected, "lab-user"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ReviewSavedCreateAsync(session.Generation, selected, "lab-user", "lab-plan"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ReviewSavedDisableAsync(session.Generation, selected, "lab-user", "*A1"));
        using var released = session.AcquireQualificationOperation(session.Generation);
    }
}
