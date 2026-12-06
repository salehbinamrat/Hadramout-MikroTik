using System.Runtime.Versioning;
using System.Security.Authentication;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed partial class DatabaseDurabilityTests
{
    [Theory]
    [InlineData("success-v6")]
    [InlineData("success-v7")]
    [InlineData("unsupported")]
    [InlineData("missing")]
    [InlineData("wrong-endpoint")]
    [InlineData("wrong-generation")]
    [InlineData("busy")]
    [InlineData("disposed")]
    [InlineData("cancelled")]
    [InlineData("invalid-username")]
    [InlineData("oversized")]
    [InlineData("authentication")]
    [InlineData("timeout")]
    [SupportedOSPlatform("windows")]
    public async Task ScopedOrdinaryApiCheckUsesExactEnrollmentAndClearsBorrowedSecrets(string scenario)
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        Guid generation = session.Generation;
        Guid router = SeedPppoeJournalRouter(session.DatabasePath);
        var target = OrdinaryApiTargetContract.Create(router, "192.168.1.1");
        if (scenario != "missing")
            Assert.True(new ManagedOrdinaryApiTargets(session).Enroll(generation, target));
        int calls = 0;
        ReadOnlyMemory<byte> capturedUser = default, capturedPassword = default;
        byte[] user = scenario == "invalid-username" ? [] : "synthetic-user"u8.ToArray();
        byte[] password = scenario == "oversized" ? new byte[4097] : "synthetic-pass"u8.ToArray();
        var result = new RouterConnectionResult(scenario == "success-v6" ? "6.49.23" :
            scenario == "unsupported" ? "5.26" : "7.21.1", scenario != "unsupported");
        var service = new ManagedOrdinaryApiConnection(session, (host, port, u, p, token, progress) =>
        {
            calls++;
            Assert.Equal(target.Host, host);
            Assert.Equal(target.Port, port);
            Assert.True(u.Span.SequenceEqual(user));
            Assert.True(p.Span.SequenceEqual(password));
            capturedUser = u;
            capturedPassword = p;
            Assert.Throws<InvalidOperationException>(() => session.AcquireQualificationOperation(generation));
            if (scenario == "authentication") throw new AuthenticationException("synthetic");
            if (scenario == "timeout") throw new TimeoutException("synthetic");
            return Task.FromResult(result);
        });
        using var cancel = new CancellationTokenSource();
        if (scenario == "cancelled") cancel.Cancel();
        var selected = scenario == "wrong-endpoint"
            ? OrdinaryApiTargetContract.Create(router, "192.168.1.2") : target;
        Task<RouterConnectionResult> Check() => service.CheckEnteredAsync(
            scenario == "wrong-generation" ? Guid.NewGuid() : generation,
            selected, user, password, cancel.Token);
        if (scenario is "success-v6" or "success-v7" or "unsupported")
            Assert.Equal(result, await Check());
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
        else if (scenario == "cancelled") await Assert.ThrowsAnyAsync<OperationCanceledException>(Check);
        else if (scenario is "invalid-username" or "oversized") await Assert.ThrowsAnyAsync<ArgumentException>(Check);
        else if (scenario == "authentication") await Assert.ThrowsAsync<AuthenticationException>(Check);
        else if (scenario == "timeout") await Assert.ThrowsAsync<TimeoutException>(Check);
        else await Assert.ThrowsAsync<InvalidOperationException>(Check);
        bool called = scenario is "success-v6" or "success-v7" or "unsupported" or "authentication" or "timeout";
        Assert.Equal(called ? 1 : 0, calls);
        if (called)
        {
            Assert.All(capturedUser.ToArray(), b => Assert.Equal((byte)0, b));
            Assert.All(capturedPassword.ToArray(), b => Assert.Equal((byte)0, b));
            Assert.True(user.AsSpan().SequenceEqual("synthetic-user"u8));
            Assert.True(password.AsSpan().SequenceEqual("synthetic-pass"u8));
        }
        Assert.Null(new RouterCredentialStore(session.DatabasePath).LoadReadOnly(router));
        if (scenario != "disposed")
        {
            using var released = session.AcquireQualificationOperation(generation);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SupportedOSPlatform("windows")]
    public async Task ScopedOrdinaryApiCheckRetainsLeaseThroughAwaitAndCancellation(bool cancelDuringRead)
    {
        using var file = new TestFile();
        string root = Path.GetDirectoryName(file.Path)!;
        using var session = ManagedDatabase.OpenSession(root);
        Guid generation = session.Generation;
        var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(session.DatabasePath), "192.168.1.1");
        Assert.True(new ManagedOrdinaryApiTargets(session).Enroll(generation, target));
        using var cancel = new CancellationTokenSource();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ReadOnlyMemory<byte> captured = default;
        var service = new ManagedOrdinaryApiConnection(session, async (host, port, u, p, token, progress) =>
        {
            captured = p;
            entered.SetResult(true);
            await release.Task;
            return new RouterConnectionResult("7.21.1", true);
        });
        Task<RouterConnectionResult> pending = service.CheckEnteredAsync(generation, target,
            "synthetic-user"u8.ToArray(), "synthetic-pass"u8.ToArray(), cancel.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            Assert.Throws<InvalidOperationException>(() => session.AcquireQualificationOperation(generation));
            Assert.True(captured.Span.SequenceEqual("synthetic-pass"u8));
            session.Dispose();
            Assert.ThrowsAny<IOException>(() => ManagedDatabase.OpenSession(root));
            if (cancelDuringRead) cancel.Cancel();
        }
        finally { release.TrySetResult(true); }
        if (cancelDuringRead) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        else Assert.Equal("7.21.1", (await pending).Version);
        Assert.All(captured.ToArray(), b => Assert.Equal((byte)0, b));
        using var reopened = ManagedDatabase.OpenSession(root);
        Assert.Equal(generation, reopened.Generation);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task ScopedOrdinaryApiPppoePreflightRejectsUnenrolledTargetBeforeNetwork()
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(session.DatabasePath), "192.168.1.1");
        var service = new ManagedOrdinaryApiConnection(session);
        byte[] user = "synthetic-user"u8.ToArray(), pass = "synthetic-pass"u8.ToArray();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ReviewAccountAsync(session.Generation, target, user, pass, "lab-user"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ReviewCreateAsync(session.Generation, target, user, pass, "lab-user", "lab-plan"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ReviewDisableAsync(session.Generation, target, user, pass, "lab-user", "*A1"));
        using var released = session.AcquireQualificationOperation(session.Generation);
    }
}
