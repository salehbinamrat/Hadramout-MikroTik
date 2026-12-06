using System.Runtime.Versioning;
using System.Security.Authentication;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed partial class DatabaseDurabilityTests
{
    [Theory]
    [InlineData(false,"success")]
    [InlineData(true,"success")]
    [InlineData(false,"repeat")]
    [InlineData(true,"repeat")]
    [InlineData(false,"name-conflict")]
    [InlineData(true,"profile-missing")]
    [InlineData(false,"session-conflict")]
    [InlineData(true,"wrong-name")]
    [InlineData(false,"wrong-profile")]
    [InlineData(true,"timeout")]
    [InlineData(false,"auth")]
    [InlineData(true,"cancel")]
    [InlineData(false,"cancel")]
    [InlineData(true,"credential-drift")]
    [InlineData(true,"missing-credential")]
    [InlineData(false,"wrong-generation")]
    [InlineData(true,"wrong-target")]
    [InlineData(false,"busy")]
    [InlineData(false,"duplicate")]
    [InlineData(true,"duplicate")]
    [InlineData(false,"storage-failure")]
    [SupportedOSPlatform("windows")]
    public async Task ManagedPppoePreparationRequiresFreshScopedRead(bool saved, string scenario)
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        string path = session.DatabasePath;
        Guid generation = session.Generation;
        var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(path), "192.168.1.1");
        Assert.True(new ManagedOrdinaryApiTargets(session).Enroll(generation, target));
        if (saved && scenario != "missing-credential")
            new ManagedOrdinaryApiCredentials(session).SaveInitial(generation, target.RouterId,
                "synthetic-user"u8, "synthetic-pass"u8);
        Guid operation = Guid.NewGuid();
        var store = new PppoeCreateIntentStore(path);
        if (scenario == "duplicate") store.Prepare(CreatePppoeIntent(target));
        if (scenario == "storage-failure")
        {
            using var c = DatabaseStore.OpenExisting(path);
            Execute(c, """
                CREATE TRIGGER synthetic_create_failure BEFORE INSERT ON pppoe_create_intents
                BEGIN SELECT RAISE(ABORT,'synthetic failure'); END;
                """);
        }
        using var cancel = new CancellationTokenSource();
        int calls = 0;
        ReadOnlyMemory<byte> capturedUser = default, capturedPass = default;
        var service = new ManagedOrdinaryApiConnection(session, RouterLocalApiCheck.CheckAsync,
            (host, port, user, pass, name, profile, token) =>
            {
                calls++;
                Assert.Equal(target.Host, host);
                Assert.Equal(target.Port, port);
                Assert.Equal("lab-user", name);
                Assert.Equal("lab-plan", profile);
                Assert.True(user.Span.SequenceEqual("synthetic-user"u8));
                Assert.True(pass.Span.SequenceEqual("synthetic-pass"u8));
                capturedUser = user;
                capturedPass = pass;
                Assert.Throws<InvalidOperationException>(() => session.AcquireQualificationOperation(generation));
                if (scenario == "timeout") throw new TimeoutException("synthetic");
                if (scenario == "auth") throw new AuthenticationException("synthetic");
                if (scenario == "cancel") cancel.Cancel();
                if (scenario == "credential-drift") new RouterCredentialStore(path).Remove(target.RouterId);
                var state = scenario switch
                {
                    "name-conflict" => PppoeCreatePreflightState.LocalNameVisible,
                    "profile-missing" => PppoeCreatePreflightState.ProfileNotVisible,
                    "session-conflict" => PppoeCreatePreflightState.VisibleSessionConflict,
                    _ => PppoeCreatePreflightState.NoVisibleLocalConflict
                };
                return Task.FromResult(new PppoeCreatePreflight(state,
                    new PppoeLocalProfile("*A2", scenario == "wrong-profile" ? "other-plan" : profile,
                        "1M", "yes", null, ""),
                    scenario == "wrong-name" ? "other-user" : name));
            });
        var selected = scenario == "wrong-target"
            ? OrdinaryApiTargetContract.Create(target.RouterId, "192.168.1.2") : target;
        Guid selectedGeneration = scenario == "wrong-generation" ? Guid.NewGuid() : generation;
        Task<PppoeCreateIntent> Prepare() => saved
            ? service.PrepareSavedCreateAsync(selectedGeneration, selected, operation, "lab-user", "lab-plan", cancel.Token)
            : service.PrepareEnteredCreateAsync(selectedGeneration, selected, operation,
                "synthetic-user"u8.ToArray(), "synthetic-pass"u8.ToArray(), "lab-user", "lab-plan", cancel.Token);
        if (scenario is "success" or "repeat")
        {
            var prepared = await Prepare();
            Assert.Equal(operation, prepared.OperationId);
            Assert.Equal(target, prepared.Target);
            Assert.Equal("lab-user", prepared.Username);
            Assert.Equal(prepared, store.Read(operation));
            if (scenario == "repeat") Assert.Equal(prepared, await Prepare());
        }
        else if (scenario == "busy")
        {
            using var lease = session.AcquireQualificationOperation(generation);
            await Assert.ThrowsAsync<InvalidOperationException>(Prepare);
        }
        else if (scenario == "timeout") await Assert.ThrowsAsync<TimeoutException>(Prepare);
        else if (scenario == "auth") await Assert.ThrowsAsync<AuthenticationException>(Prepare);
        else if (scenario == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(Prepare);
        else if (scenario is "name-conflict" or "profile-missing" or "session-conflict" or "wrong-name" or "wrong-profile")
            await Assert.ThrowsAsync<ArgumentException>(Prepare);
        else await Assert.ThrowsAsync<InvalidOperationException>(Prepare);
        int expectedCalls = scenario switch
        {
            "missing-credential" or "wrong-generation" or "wrong-target" or "busy" => 0,
            "repeat" => 2,
            _ => 1
        };
        Assert.Equal(expectedCalls, calls);
        if (scenario is not ("success" or "repeat")) Assert.Null(store.Read(operation));
        if (calls > 0)
        {
            Assert.All(capturedUser.ToArray(), b => Assert.Equal((byte)0, b));
            Assert.All(capturedPass.ToArray(), b => Assert.Equal((byte)0, b));
        }
        using var released = session.AcquireQualificationOperation(generation);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreatePreparationTransactionGuardAlsoProtectsExactRepeat(bool repeat)
    {
        using var file = new TestFile();
        var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(file.Path), "192.168.1.1");
        Assert.True(new OrdinaryApiTargetStore(file.Path).Enroll(target));
        var intent = CreatePppoeIntent(target);
        var store = new PppoeCreateIntentStore(file.Path);
        if (repeat) store.Prepare(intent);
        using var cancel = new CancellationTokenSource();
        int checks = 0;
        Assert.ThrowsAny<OperationCanceledException>(() => store.Prepare(intent, cancel.Token, (c, tx) =>
        {
            checks++;
            cancel.Cancel();
        }));
        Assert.Equal(1, checks);
        Assert.Equal(repeat ? intent : null, store.Read(intent.OperationId));
        Assert.Throws<InvalidOperationException>(() => store.Prepare(intent, default, (c, tx) =>
            throw new InvalidOperationException("synthetic binding drift")));
        Assert.Equal(repeat ? intent : null, store.Read(intent.OperationId));
        Assert.Equal(intent, store.Prepare(intent));
    }
}
