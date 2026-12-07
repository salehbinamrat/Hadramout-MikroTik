using System.Runtime.Versioning;
using System.Security.Cryptography;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

[SupportedOSPlatform("windows")]
public sealed class PppoeSubscriberCredentialTests
{
    private static readonly Guid Operation = Guid.NewGuid();
    private static readonly Guid Generation = Guid.NewGuid();
    private static readonly Guid Router = Guid.NewGuid();
    private static readonly PppoeLocalProfile Profile = new("*A1", "lab-plan", "1M", "yes", null, "");

    private static PppoeCreateIntent Intent(Guid? operation = null, Guid? router = null,
        string host = "192.168.1.1", int port = 8728, string username = "lab-user", PppoeLocalProfile? profile = null)
    {
        var target = OrdinaryApiTargetContract.Create(router ?? Router, host, port);
        var selected = profile ?? Profile;
        return PppoeCreateIntent.Prepare(operation ?? Operation, target, username, selected.Name,
            new(PppoeCreatePreflightState.NoVisibleLocalConflict, selected, username, target));
    }

    [Fact]
    public void ExactScopeRoundTripsAndLeaseDisposalWipesOwnedBytes()
    {
        var envelope = PppoeSubscriberCredential.Protect(Generation, Intent(), "synthetic-lab"u8);
        using var lease = PppoeSubscriberCredential.Open(Generation, Intent(), envelope);
        var held = lease.Password;
        Assert.True(held.Span.SequenceEqual("synthetic-lab"u8));
        lease.Dispose();
        Assert.All(held.ToArray(), b => Assert.Equal((byte)0, b));
        Assert.Throws<ObjectDisposedException>(() => { _ = lease.Password; });
    }

    [Theory]
    [InlineData("generation")]
    [InlineData("operation")]
    [InlineData("router")]
    [InlineData("host")]
    [InlineData("port")]
    [InlineData("username")]
    [InlineData("profile-id")]
    [InlineData("profile-name")]
    [InlineData("null-empty")]
    [InlineData("tamper")]
    public void CredentialCannotBeReboundOrOpenedAfterTampering(string scenario)
    {
        var intent = Intent();
        var envelope = PppoeSubscriberCredential.Protect(Generation, intent, "synthetic-lab"u8);
        var other = scenario switch
        {
            "operation" => Intent(operation: Guid.NewGuid()),
            "router" => Intent(router: Guid.NewGuid()),
            "host" => Intent(host: "192.168.1.2"),
            "port" => Intent(port: 8729),
            "username" => Intent(username: "other-user"),
            "profile-id" => Intent(profile: Profile with { RemoteId = "*A2" }),
            "profile-name" => Intent(profile: Profile with { Name = "other-plan" }),
            "null-empty" => Intent(profile: Profile with { IdleTimeoutRaw = null }),
            _ => intent
        };
        if (scenario == "tamper") envelope[^1] ^= 1;
        var expectedGeneration = scenario == "generation" ? Guid.NewGuid() : Generation;
        Assert.Throws<CryptographicException>(() => PppoeSubscriberCredential.Open(expectedGeneration, other, envelope));
    }

    [Fact]
    public void EmptyAndMalformedPasswordIsRejectedBeforeProtection()
    {
        var intent = Intent();
        Assert.Throws<ArgumentException>(() => PppoeSubscriberCredential.Protect(Generation, intent, []));
        Assert.Throws<ArgumentException>(() => PppoeSubscriberCredential.Protect(Generation, intent, [0xff]));
        Assert.Throws<ArgumentException>(() => PppoeSubscriberCredential.Protect(Guid.Empty, intent, "synthetic"u8));
    }
}
