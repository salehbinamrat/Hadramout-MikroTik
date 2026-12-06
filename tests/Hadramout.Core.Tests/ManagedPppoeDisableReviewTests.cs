using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Authentication;
using System.Text;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed partial class DatabaseDurabilityTests
{
    [Theory]
    [InlineData("prepare")]
    [InlineData("prepared-review")]
    [InlineData("missing")]
    [InlineData("wrong-generation")]
    [InlineData("busy")]
    [InlineData("disposed")]
    [InlineData("cancel-before")]
    [SupportedOSPlatform("windows")]
    public async Task ManagedPppoeLocalAdmissionDoesNotContactRouter(string scenario)
    {
        using var file = new TestFile();
        string root = Path.GetDirectoryName(file.Path)!;
        using var session = ManagedDatabase.OpenSession(root);
        var service = new ManagedPppoeDisableJournal(session);
        Guid generation = session.Generation;
        Guid router = SeedPppoeJournalRouter(session.DatabasePath);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var intent = PppoeDisableIntent.Prepare(Guid.NewGuid(), router, "127.0.0.1",
            ((IPEndPoint)listener.LocalEndpoint).Port,
            new(PppoeDisablePreflightState.NoVisibleSessionConflict,
                new("*A1", "lab-user", "lab-plan", "pppoe", false)));
        using var cancel = new CancellationTokenSource();
        if (scenario == "prepare")
        {
            var prepared = service.Prepare(generation, intent);
            Assert.Equal(PppoeDisableIntentState.Prepared, prepared.State);
            Assert.Equal(prepared, service.Read(generation, intent.OperationId));
        }
        else
        {
            if (scenario != "missing") service.Prepare(generation, intent);
            Task<PppoeDisableReviewState> Review() => service.ReviewAsync(
                scenario == "wrong-generation" ? Guid.NewGuid() : generation,
                intent.OperationId, "synthetic-user"u8.ToArray(), "synthetic-password"u8.ToArray(), cancel.Token);
            if (scenario == "prepared-review")
                Assert.Equal(PppoeDisableReviewState.NoDispatchRecorded, await Review());
            else if (scenario == "busy")
            {
                using var held = session.AcquireQualificationOperation(generation);
                await Assert.ThrowsAsync<InvalidOperationException>(Review);
            }
            else if (scenario == "disposed")
            {
                session.Dispose();
                await Assert.ThrowsAsync<ObjectDisposedException>(Review);
            }
            else if (scenario == "cancel-before")
            {
                cancel.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(Review);
            }
            else await Assert.ThrowsAsync<InvalidOperationException>(Review);
        }
        Assert.False(listener.Pending());
        if (scenario != "disposed")
        {
            using var released = session.AcquireQualificationOperation(generation);
        }
    }

    [Theory]
    [InlineData("success")]
    [InlineData("dispose-during-read")]
    [InlineData("state-drift")]
    [InlineData("login-rejected")]
    [InlineData("cancel-during-read")]
    [SupportedOSPlatform("windows")]
    public async Task ManagedPppoeReadbackRetainsGenerationAndNeverAdvancesJournal(string scenario)
    {
        using var file = new TestFile();
        string root = Path.GetDirectoryName(file.Path)!;
        using var session = ManagedDatabase.OpenSession(root);
        Guid generation = session.Generation;
        string path = session.DatabasePath;
        Guid router = SeedPppoeJournalRouter(path);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var intent = PppoeDisableIntent.Prepare(Guid.NewGuid(), router, "127.0.0.1",
            ((IPEndPoint)listener.LocalEndpoint).Port,
            new(PppoeDisablePreflightState.NoVisibleSessionConflict,
                new("*A1", "lab-user", "lab-plan", "pppoe", false)));
        var service = new ManagedPppoeDisableJournal(session);
        var row = service.Prepare(generation, intent);
        // Synthetic retained claim only. No router dispatch exists here.
        var store = new PppoeDisableJournalStore(path);
        Assert.True(store.TryAdvance(row, PppoeDisableIntentState.DispatchStarted));
        var started = store.Read(intent.OperationId)!;

        Task Send(Stream stream, params string[] words) =>
            RouterOsWireCodec.WriteSentenceAsync(stream, words.Select(w =>
                (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(w)).ToArray(), deadline.Token).AsTask();
        async Task Expect(Stream stream, params string[] words) =>
            Assert.Equal(words, (await RouterOsWireCodec.ReadSentenceAsync(stream, deadline.Token))
                .Select(Encoding.UTF8.GetString));

        async Task Peer()
        {
            using var client = await listener.AcceptTcpClientAsync(deadline.Token);
            using var stream = client.GetStream();
            await Expect(stream, "/login", "=name=synthetic-user", "=password=synthetic-password");
            Assert.Throws<InvalidOperationException>(() => session.AcquireQualificationOperation(generation));
            Assert.ThrowsAny<IOException>(() => ManagedDatabase.OpenSession(root));
            if (scenario == "dispose-during-read")
            {
                session.Dispose();
                Assert.ThrowsAny<IOException>(() => ManagedDatabase.OpenSession(root));
            }
            if (scenario == "state-drift")
                Assert.True(store.TryAdvance(started, PppoeDisableIntentState.Indeterminate));
            if (scenario == "login-rejected") await Send(stream, "!trap");
            else
            {
                await Send(stream, "!done");
                await Expect(stream, "/system/resource/print", "=.proplist=version");
                if (scenario == "cancel-during-read") cancel.Cancel();
                else
                {
                    await Send(stream, "!re", "=version=7.21.1");
                    await Send(stream, "!done");
                    for (int i = 0; i < 2; i++)
                    {
                        await Expect(stream, "/ppp/secret/print", "=.proplist=.id,name,profile,service,disabled", "?name=lab-user");
                        await Send(stream, "!re", "=.id=*A1", "=name=lab-user", "=profile=lab-plan",
                            "=service=pppoe", "=disabled=yes");
                        await Send(stream, "!done");
                        await Expect(stream, "/ppp/active/print", "=.proplist=.id,name,service,uptime",
                            "?name=lab-user", "?service=pppoe", "?#&");
                        await Send(stream, "!done");
                    }
                }
            }
            Assert.Equal(0, await stream.ReadAsync(new byte[1], deadline.Token));
        }

        Task peer = Peer();
        try
        {
            Task<PppoeDisableReviewState> Review() => service.ReviewAsync(generation, intent.OperationId,
                "synthetic-user"u8.ToArray(), "synthetic-password"u8.ToArray(), cancel.Token);
            if (scenario == "state-drift") await Assert.ThrowsAsync<InvalidOperationException>(Review);
            else if (scenario == "login-rejected") await Assert.ThrowsAsync<AuthenticationException>(Review);
            else if (scenario == "cancel-during-read") await Assert.ThrowsAnyAsync<OperationCanceledException>(Review);
            else Assert.Equal(PppoeDisableReviewState.DisabledVisibleUnattributed, await Review());
        }
        finally { await peer; }
        Assert.Equal(scenario == "state-drift" ? PppoeDisableIntentState.Indeterminate :
            PppoeDisableIntentState.DispatchStarted, store.Read(intent.OperationId)!.State);
        Assert.False(deadline.IsCancellationRequested);
        Assert.False(listener.Pending());
        if (scenario == "dispose-during-read")
        {
            using var reopened = ManagedDatabase.OpenSession(root);
            Assert.Equal(generation, reopened.Generation);
        }
        else
        {
            using var released = session.AcquireQualificationOperation(generation);
        }
    }
}
