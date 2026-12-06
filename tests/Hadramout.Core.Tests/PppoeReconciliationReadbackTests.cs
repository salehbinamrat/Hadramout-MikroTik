using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class PppoeReconciliationReadbackTests
{
    [Theory]
    [InlineData("6.49.23", "disabled", (int)PppoeDisableReviewState.DisabledVisibleUnattributed)]
    [InlineData("7.21.1", "disabled", (int)PppoeDisableReviewState.DisabledVisibleUnattributed)]
    [InlineData("7.21.1", "enabled", (int)PppoeDisableReviewState.EnabledVisibleUnattributed)]
    [InlineData("7.21.1", "absent", (int)PppoeDisableReviewState.AccountNotVisible)]
    [InlineData("7.21.1", "early-session", (int)PppoeDisableReviewState.VisibleSessionConflict)]
    [InlineData("7.21.1", "late-session", (int)PppoeDisableReviewState.VisibleSessionConflict)]
    [InlineData("7.21.1", "recreated", (int)PppoeDisableReviewState.ObservationConflict)]
    [InlineData("7.21.1", "service-drift", (int)PppoeDisableReviewState.ObservationConflict)]
    [InlineData("7.21.1", "profile-drift", (int)PppoeDisableReviewState.ObservationConflict)]
    [InlineData("7.21.1", "disappears", (int)PppoeDisableReviewState.ObservationConflict)]
    [InlineData("7.21.1", "login-trap", -1)]
    [InlineData("7.21.1", "session-trap", -1)]
    [InlineData("7.21.1", "incomplete", -1)]
    [InlineData("7.21.1", "cancel", -1)]
    [InlineData("8.0.1", "unsupported", -1)]
    public async Task ReadbackUsesOnlyExactReadCommands(string version, string scenario, int expected)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var intent = MakeIntent(port);
        Task peer = Serve();
        Task Send(Stream stream, params string[] words) =>
            RouterOsWireCodec.WriteSentenceAsync(stream, words.Select(w =>
                (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(w)).ToArray(), deadline.Token).AsTask();
        async Task Expect(Stream stream, params string[] words) =>
            Assert.Equal(words, (await RouterOsWireCodec.ReadSentenceAsync(stream, deadline.Token))
                .Select(Encoding.UTF8.GetString));

        async Task Account(Stream stream, bool second)
        {
            await Expect(stream, "/ppp/secret/print", "=.proplist=.id,name,profile,service,disabled", "?name=lab-user");
            if (scenario != "absent" && !(second && scenario == "disappears"))
                await Send(stream, "!re",
                    second && scenario == "recreated" ? "=.id=*B1" : "=.id=*A1",
                    "=name=lab-user", second && scenario == "profile-drift" ? "=profile=other-plan" : "=profile=lab-plan",
                    second && scenario == "service-drift" ? "=service=any" : "=service=pppoe",
                    scenario == "enabled" ? "=disabled=no" : "=disabled=yes");
            await Send(stream, "!done");
        }

        async Task<bool> Sessions(Stream stream, bool second)
        {
            await Expect(stream, "/ppp/active/print", "=.proplist=.id,name,service,uptime",
                "?name=lab-user", "?service=pppoe", "?#&");
            if (!second && scenario == "cancel") { cancel.Cancel(); return false; }
            if (!second && scenario == "session-trap")
            {
                await Send(stream, "!trap", "=category=1"); return false;
            }
            if ((!second && scenario == "early-session") || (second && scenario == "late-session") ||
                (!second && scenario == "incomplete"))
                await Send(stream, "!re", "=.id=*A3", "=name=lab-user", "=service=pppoe", "=uptime=1m");
            if (!second && scenario == "incomplete") return false;
            await Send(stream, "!done");
            return true;
        }

        async Task Serve()
        {
            using var client = await listener.AcceptTcpClientAsync(deadline.Token);
            using var stream = client.GetStream();
            await Expect(stream, "/login", "=name=synthetic-user", "=password=synthetic-password");
            if (scenario == "login-trap") await Send(stream, "!trap");
            else
            {
                await Send(stream, "!done");
                await Expect(stream, "/system/resource/print", "=.proplist=version");
                await Send(stream, "!re", "=version=" + version);
                await Send(stream, "!done");
                if (scenario != "unsupported")
                {
                    await Account(stream, false);
                    if (await Sessions(stream, false))
                    {
                        await Account(stream, true);
                        await Sessions(stream, true);
                    }
                    else if (scenario == "incomplete") return;
                }
            }
            Assert.Equal(0, await stream.ReadAsync(new byte[1], deadline.Token));
        }

        try
        {
            Task<PppoeDisableReviewObservation> Read() => RouterLocalApiCheck.ReadPppoeDisableObservationAsync(
                intent, "synthetic-user"u8.ToArray(), "synthetic-password"u8.ToArray(), cancel.Token);
            if (scenario == "login-trap") await Assert.ThrowsAsync<AuthenticationException>(Read);
            else if (scenario == "unsupported") await Assert.ThrowsAsync<NotSupportedException>(Read);
            else if (scenario == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(Read);
            else if (scenario == "session-trap") await Assert.ThrowsAsync<InvalidDataException>(Read);
            else if (scenario == "incomplete")
            {
                var error = await Record.ExceptionAsync(Read);
                Assert.True(error is EndOfStreamException or InvalidDataException, error?.GetType().Name);
            }
            else
            {
                var observation = await Read();
                Assert.True(observation.Completed);
                Assert.Equal(intent.RouterId, observation.RouterId);
                Assert.Equal(intent.Host, observation.Host);
                Assert.Equal(intent.Port, observation.Port);
                Assert.Equal(version, observation.Version);
                Assert.Equal((PppoeDisableReviewState)expected,
                    PppoeDisableReconciliation.Classify(intent, PppoeDisableIntentState.Indeterminate, observation));
            }
        }
        finally { await peer; }
        Assert.False(deadline.IsCancellationRequested);
        Assert.False(listener.Pending());
        using var released = RouterOsReadRecovery.AcquireEndpoint("127.0.0.1", port, deadline.Token);
    }

    [Fact]
    public async Task CancelledReadDoesNotOpenSocket()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RouterLocalApiCheck.ReadPppoeDisableObservationAsync(
                MakeIntent(((IPEndPoint)listener.LocalEndpoint).Port),
                "synthetic-user"u8.ToArray(), "synthetic-password"u8.ToArray(), cancel.Token));
        Assert.False(listener.Pending());
    }

    private static PppoeDisableIntent MakeIntent(int port) =>
        PppoeDisableIntent.Prepare(Guid.NewGuid(), Guid.NewGuid(), "127.0.0.1", port,
            new(PppoeDisablePreflightState.NoVisibleSessionConflict,
                new("*A1", "lab-user", "lab-plan", "pppoe", false)));
}
