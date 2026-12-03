using System.Runtime.Versioning;
using System.Text;
using Hadramout.Core;
using Hadramout.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed partial class DatabaseDurabilityTests
{
    [Theory]
    [InlineData("ack-id")]
    [InlineData("bare")]
    [InlineData("password")]
    [InlineData("trap-after")]
    [InlineData("eof-after")]
    [InlineData("cancel-after")]
    [InlineData("local-conflict")]
    [InlineData("profile-missing")]
    [InlineData("session-conflict")]
    [InlineData("profile-drift")]
    [InlineData("server-missing")]
    [InlineData("server-drift")]
    [InlineData("server-disabled")]
    [InlineData("unsupported")]
    [InlineData("missing-secret")]
    [InlineData("already-claimed")]
    [InlineData("stale-before")]
    [InlineData("stale-during")]
    [InlineData("cancel-before")]
    [InlineData("cancel-during")]
    [InlineData("stale-after-send")]
    [SupportedOSPlatform("windows")]
    public async Task HotspotCreationQualificationClaimsBeforeSendingAndNeverRetries(string scenario)
    {
        using var file = new TestFile();
        Guid id = SeedReservation(file.Path, BackendKind.Hotspot);
        Guid router;
        using (var c = DatabaseStore.OpenExisting(file.Path))
        using (var db = Context(c)) router = db.Routers.Single().Id;
        EnrollIntentTarget(file.Path, router);
        var intent = new HotspotCreateIntentStore(file.Path).Prepare(id, "day");
        var journal = new HotspotCreateClaimStore(file.Path);
        var credentials = new HotspotVoucherCredentialStore(file.Path);
        if (scenario == "password") credentials.SavePassword(id, "fixture-password"u8);
        else if (scenario != "missing-secret") credentials.SaveUsernameOnly(id);
        if (scenario == "already-claimed")
        {
            using var lease = journal.TryClaimForQualification(intent, "lab-server");
            Assert.NotNull(lease);
        }
        using var cancel = new CancellationTokenSource();
        if (scenario == "cancel-before") cancel.Cancel();
        if (scenario == "stale-before")
        {
            using var c = DatabaseStore.OpenExisting(file.Path);
            Execute(c, "UPDATE plans SET Name='changed';");
        }
        using var response = new MemoryStream();
        async Task Sentence(params string[] words) => await RouterOsWireCodec.WriteSentenceAsync(response,
            words.Select(x => (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(x)).ToArray(), default);
        async Task Done() => await Sentence("!done");
        async Task Server(string remote, string disabled = "no")
        {
            await Sentence("!re", "=.id=" + remote, "=name=lab-server", "=disabled=" + disabled);
            await Done();
        }
        async Task Profile(string remote)
        {
            await Sentence("!re", "=.id=" + remote, "=name=day");
            await Done();
        }
        // Exact server is bracketed around the existing repeated preflight.
        if (scenario == "server-missing") await Done();
        else await Server("*10", scenario == "server-disabled" ? "yes" : "no");
        await Sentence("!re", "=version=" + (scenario == "unsupported" ? "5.26" : "6.49.23"));
        await Done();
        if (scenario == "local-conflict")
            await Sentence("!re", "=.id=*20", "=name=" + intent.Username, "=disabled=no");
        await Done();
        if (scenario == "profile-missing") await Done();
        else await Profile("*30");
        if (scenario == "session-conflict")
            await Sentence("!re", "=.id=*40", "=user=" + intent.Username, "=server=lab-server");
        await Done();
        await Profile(scenario == "profile-drift" ? "*31" : "*30");
        await Done();
        await Done();
        await Server(scenario == "server-drift" ? "*11" : "*10");
        long writeReplyOffset = response.Length;
        if (scenario == "trap-after") await Sentence("!trap");
        else if (scenario != "eof-after")
        {
            if (scenario == "bare") await Done();
            else await Sentence("!done", "=ret=*AB");
        }
        var stream = new CreateQualificationDuplex(response.ToArray(), position =>
        {
            if (position == 0)
            {
                if (scenario == "cancel-during") cancel.Cancel();
                if (scenario == "stale-during")
                {
                    using var c = DatabaseStore.OpenExisting(file.Path);
                    Execute(c, "UPDATE plans SET Name='changed';");
                }
            }
            if (position == writeReplyOffset)
            {
                Assert.Equal(HotspotCreateClaimState.DispatchStarted, journal.Read(id));
                if (scenario == "cancel-after") cancel.Cancel();
                if (scenario == "stale-after-send")
                {
                    using var c = DatabaseStore.OpenExisting(file.Path);
                    Execute(c, "UPDATE plans SET Name='changed';");
                }
            }
        });
        using (stream)
        {
            var service = new HotspotQualificationCreate(file.Path);
            if (scenario is "stale-before" or "stale-during" or "stale-after-send")
                await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateOnceAsync(intent, "lab-server", stream, cancel.Token));
            else if (scenario is "cancel-before" or "cancel-during")
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.CreateOnceAsync(intent, "lab-server", stream, cancel.Token));
            else if (scenario is "profile-drift" or "server-drift" or "server-disabled")
                await Assert.ThrowsAsync<InvalidDataException>(() => service.CreateOnceAsync(intent, "lab-server", stream, cancel.Token));
            else if (scenario == "unsupported")
                await Assert.ThrowsAsync<NotSupportedException>(() => service.CreateOnceAsync(intent, "lab-server", stream, cancel.Token));
            else
            {
                var result = await service.CreateOnceAsync(intent, "lab-server", stream, cancel.Token);
                var expected = scenario switch
                {
                    "local-conflict" or "profile-missing" or "session-conflict" or "server-missing" => HotspotQualificationCreateOutcome.PreflightBlocked,
                    "missing-secret" or "already-claimed" => HotspotQualificationCreateOutcome.ClaimUnavailable,
                    "trap-after" or "eof-after" or "cancel-after" => HotspotQualificationCreateOutcome.Indeterminate,
                    _ => HotspotQualificationCreateOutcome.Acknowledged
                };
                Assert.Equal(expected, result);
            }
            Assert.True(stream.Closed);
            bool sent = scenario is "ack-id" or "bare" or "password" or "trap-after" or "eof-after" or "cancel-after" or "stale-after-send";
            using var capture = new MemoryStream(stream.ToArray());
            var commands = new List<string[]>();
            while (capture.Position < capture.Length)
                commands.Add((await RouterOsWireCodec.ReadSentenceAsync(capture, default)).Select(x => Encoding.UTF8.GetString(x)).ToArray());
            var writes = commands.Where(x => x[0] == "/ip/hotspot/user/add").ToArray();
            Assert.Equal(sent ? 1 : 0, writes.Length);
            Assert.All(commands.Where(x => x[0] != "/ip/hotspot/user/add"), x => Assert.EndsWith("/print", x[0]));
            if (sent)
            {
                Assert.Equal(new[] { "/ip/hotspot/user/add", "=name=" + intent.Username, "=profile=day", "=server=lab-server",
                    scenario == "password" ? "=password=fixture-password" : "=password=", "=disabled=yes",
                    "=comment=hmk-hotspot-create:" + id.ToString("N") }, writes[0]);
                Assert.Equal(writes[0], commands[^1]);
                Assert.Null(journal.TryClaimForQualification(intent, "lab-server"));
                if (scenario is "ack-id" or "bare" or "password")
                {
                    Assert.Equal(HotspotCreateClaimState.DispatchStarted, journal.Read(id));
                    var ack = journal.ReadAcknowledgement(id);
                    Assert.NotNull(ack);
                    Assert.Equal(scenario == "bare" ? null : "*AB", ack.ReturnedId);
                }
                else
                {
                    Assert.Equal(HotspotCreateClaimState.Indeterminate, journal.Read(id));
                    Assert.Null(journal.ReadAcknowledgement(id));
                }
            }
            else
                Assert.Equal(scenario == "already-claimed" ? HotspotCreateClaimState.DispatchStarted : (HotspotCreateClaimState?)null, journal.Read(id));
            if (scenario is "stale-before" or "cancel-before" or "already-claimed") Assert.Empty(commands);
            Assert.Null(journal.ReadCreationRecovery(id));
            Assert.Null(journal.ReadDisabledObservationId(id));
        }
    }

    private sealed class CreateQualificationDuplex(byte[] response, Action<long> onRead) : MemoryStream
    {
        private readonly MemoryStream input = new(response, writable: false);
        private long lastPosition = -1;
        internal bool Closed { get; private set; }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (input.Position != lastPosition)
            {
                lastPosition = input.Position;
                onRead(lastPosition);
            }
            return input.ReadAsync(buffer, cancellationToken);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) { Closed = true; input.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
