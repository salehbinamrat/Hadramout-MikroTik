using Hadramout.Core;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class RouterOsSessionCountTests
{
    [Theory]
    [InlineData(BackendKind.Hotspot, RouterOsFamily.V6, 0L)]
    [InlineData(BackendKind.Hotspot, RouterOsFamily.V7, 27L)]
    [InlineData(BackendKind.Pppoe, RouterOsFamily.V6, 15L)]
    [InlineData(BackendKind.Pppoe, RouterOsFamily.V7, long.MaxValue)]
    public void CompletedSupportedCountIsPreserved(BackendKind backend, RouterOsFamily family, long count)
    {
        var observation = new RouterOsSessionCount(backend, family, RouterOsServiceProbeState.Readable, count);
        Assert.Equal<long?>(count, observation.ConfirmedCount);
    }

    [Theory]
    [InlineData(RouterOsServiceProbeState.Rejected)]
    [InlineData(RouterOsServiceProbeState.ConnectionTerminated)]
    [InlineData(RouterOsServiceProbeState.NotApplicable)]
    public void UnconfirmedStateNeverPublishesCount(RouterOsServiceProbeState state) =>
        Assert.Null(new RouterOsSessionCount(BackendKind.Hotspot, RouterOsFamily.V6, state, 0).ConfirmedCount);

    [Fact]
    public void UnknownOrInvalidCountsAreNotZero()
    {
        Assert.Null(new RouterOsSessionCount(BackendKind.Pppoe, RouterOsFamily.V7, RouterOsServiceProbeState.Readable).ConfirmedCount);
        Assert.Null(new RouterOsSessionCount(BackendKind.Pppoe, RouterOsFamily.V7, RouterOsServiceProbeState.Readable, -1).ConfirmedCount);
        Assert.Null(new RouterOsSessionCount(BackendKind.Hotspot, RouterOsFamily.Unsupported, RouterOsServiceProbeState.Readable, 0).ConfirmedCount);
        Assert.Null(new RouterOsSessionCount(BackendKind.UserManager6, RouterOsFamily.V6, RouterOsServiceProbeState.Readable, 0).ConfirmedCount);
        Assert.Null(new RouterOsSessionCount(BackendKind.UserManager7, RouterOsFamily.V7, RouterOsServiceProbeState.Readable, 0).ConfirmedCount);
    }
}
