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
    [InlineData(false,"missing-intent")]
    [InlineData(true,"changed-intent")]
    [InlineData(false,"profile-drift")]
    [InlineData(true,"null-empty")]
    [InlineData(true,"name-conflict")]
    [InlineData(false,"session-conflict")]
    [InlineData(true,"timeout")]
    [InlineData(false,"auth")]
    [InlineData(false,"cancel")]
    [InlineData(true,"cancel")]
    [InlineData(true,"credential-drift")]
    [InlineData(true,"missing-credential")]
    [InlineData(false,"wrong-generation")]
    [InlineData(true,"busy")]
    [InlineData(false,"storage-failure")]
    [InlineData(true,"concurrent-claim")]
    [SupportedOSPlatform("windows")]
    public async Task ManagedPppoeCreateClaimRequiresFreshExactScopedRead(bool saved, string scenario)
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
        var intents = new PppoeCreateIntentStore(path);
        var intent = CreatePppoeIntent(target);
        if (scenario != "missing-intent") intents.Prepare(intent);
        var claims = new PppoeCreateClaimStore(path);
        Guid claimId = Guid.NewGuid();
        PppoeCreateDispatchClaim? competing = null;
        if (scenario == "storage-failure")
        {
            using var c = DatabaseStore.OpenExisting(path);
            Execute(c, """
                CREATE TRIGGER synthetic_claim_failure BEFORE INSERT ON pppoe_create_claims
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
                Assert.Equal(intent.Username, name);
                Assert.Equal(intent.ExpectedProfile.Name, profile);
                Assert.True(user.Span.SequenceEqual("synthetic-user"u8));
                Assert.True(pass.Span.SequenceEqual("synthetic-pass"u8));
                capturedUser = user;
                capturedPass = pass;
                Assert.Throws<InvalidOperationException>(() => session.AcquireQualificationOperation(generation));
                if (scenario == "timeout") throw new TimeoutException("synthetic");
                if (scenario == "auth") throw new AuthenticationException("synthetic");
                if (scenario == "cancel") cancel.Cancel();
                if (scenario == "credential-drift") new RouterCredentialStore(path).Remove(target.RouterId);
                if (scenario == "concurrent-claim") competing = claims.Claim(intent, Guid.NewGuid());
                var state = scenario switch
                {
                    "name-conflict" => PppoeCreatePreflightState.LocalNameVisible,
                    "session-conflict" => PppoeCreatePreflightState.VisibleSessionConflict,
                    _ => PppoeCreatePreflightState.NoVisibleLocalConflict
                };
                var expectedProfile = intent.ExpectedProfile;
                var observed = new PppoeLocalProfile(expectedProfile.RemoteId, profile,
                    scenario == "profile-drift" ? "2M" : expectedProfile.RateLimitRaw,
                    expectedProfile.OnlyOneRaw, expectedProfile.SessionTimeoutRaw,
                    scenario == "null-empty" ? null : expectedProfile.IdleTimeoutRaw);
                return Task.FromResult(new PppoeCreatePreflight(state, observed, name));
            });
        var selected = scenario == "changed-intent"
            ? CreatePppoeIntent(target, "other", intent.OperationId) : intent;
        Guid selectedGeneration = scenario == "wrong-generation" ? Guid.NewGuid() : generation;
        byte[] enteredUser = "synthetic-user"u8.ToArray();
        byte[] enteredPass = "synthetic-pass"u8.ToArray();
        Task<PppoeCreateDispatchClaim> Claim() => saved
            ? service.ClaimSavedCreateAsync(selectedGeneration, selected, claimId, cancel.Token)
            : service.ClaimEnteredCreateAsync(selectedGeneration, selected, claimId,
                enteredUser, enteredPass, cancel.Token);
        PppoeCreateDispatchClaim? committed = null;
        if (scenario is "success" or "repeat")
        {
            committed = await Claim();
            Assert.Equal(intent, committed.Intent);
            Assert.Equal(claimId, committed.ClaimId);
            if (scenario == "repeat")
                await Assert.ThrowsAsync<InvalidOperationException>(Claim);
        }
        else if (scenario == "busy")
        {
            using var lease = session.AcquireQualificationOperation(generation);
            await Assert.ThrowsAsync<InvalidOperationException>(Claim);
        }
        else if (scenario == "timeout") await Assert.ThrowsAsync<TimeoutException>(Claim);
        else if (scenario == "auth") await Assert.ThrowsAsync<AuthenticationException>(Claim);
        else if (scenario == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(Claim);
        else if (scenario is "name-conflict" or "session-conflict")
            await Assert.ThrowsAsync<ArgumentException>(Claim);
        else await Assert.ThrowsAsync<InvalidOperationException>(Claim);
        int expectedCalls = scenario switch
        {
            "missing-intent" or "changed-intent" or "missing-credential" or "wrong-generation" or "busy" => 0,
            _ => 1
        };
        Assert.Equal(expectedCalls, calls);
        Assert.Equal(committed ?? competing, claims.Read(intent.OperationId));
        Assert.Equal(scenario == "missing-intent" ? null : intent, intents.Read(intent.OperationId));
        if (calls > 0)
        {
            Assert.All(capturedUser.ToArray(), b => Assert.Equal((byte)0, b));
            Assert.All(capturedPass.ToArray(), b => Assert.Equal((byte)0, b));
        }
        Assert.True(enteredUser.AsSpan().SequenceEqual("synthetic-user"u8));
        Assert.True(enteredPass.AsSpan().SequenceEqual("synthetic-pass"u8));
        using var released = session.AcquireQualificationOperation(generation);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClaimTransactionGuardRejectsBeforeCommit(bool cancelDuringGuard)
    {
        using var file = new TestFile();
        var target = OrdinaryApiTargetContract.Create(SeedPppoeJournalRouter(file.Path), "192.168.1.1");
        Assert.True(new OrdinaryApiTargetStore(file.Path).Enroll(target));
        var intent = new PppoeCreateIntentStore(file.Path).Prepare(CreatePppoeIntent(target));
        var claims = new PppoeCreateClaimStore(file.Path);
        using var cancel = new CancellationTokenSource();
        int checks = 0;
        Guid id = Guid.NewGuid();
        void Guard(Microsoft.Data.Sqlite.SqliteConnection c, Microsoft.Data.Sqlite.SqliteTransaction tx)
        {
            checks++;
            if (cancelDuringGuard) cancel.Cancel();
            else throw new InvalidOperationException("synthetic binding drift");
        }
        if (cancelDuringGuard)
            Assert.ThrowsAny<OperationCanceledException>(() => claims.Claim(intent, id, cancel.Token, Guard));
        else
            Assert.Throws<InvalidOperationException>(() => claims.Claim(intent, id, cancel.Token, Guard));
        Assert.Equal(1, checks);
        Assert.Null(claims.Read(intent.OperationId));
        Assert.Equal(id, claims.Claim(intent, id).ClaimId);
    }
}
