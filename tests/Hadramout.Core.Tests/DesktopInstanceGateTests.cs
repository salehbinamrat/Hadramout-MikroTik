using System.Runtime.Versioning;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

[SupportedOSPlatform("windows")]
public sealed class DesktopInstanceGateTests
{
    [Fact]
    public void DuplicateSignalsOwnerWithoutAcquiringAndReleaseAllowsRestart()
    {
        string name = NewName();
        using (var owner = DesktopInstanceGate.TryAcquireNamed(name))
        {
            Assert.NotNull(owner);
            Assert.False(TryOnOtherThread(name));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            Assert.True(owner.WaitForActivation(deadline.Token));
            Assert.False(TryOnOtherThread(name));
            Assert.True(owner.WaitForActivation(deadline.Token));
        }
        Assert.True(TryOnOtherThread(name));
    }

    [Fact]
    public void SeparateNamesDoNotBlockEachOther()
    {
        using var owner = DesktopInstanceGate.TryAcquireNamed(NewName());
        Assert.NotNull(owner);
        Assert.True(TryOnOtherThread(NewName()));
    }

    [Fact]
    public void CancellationWinsEvenWithPendingActivation()
    {
        string name = NewName();
        using var owner = DesktopInstanceGate.TryAcquireNamed(name);
        Assert.NotNull(owner);
        Assert.False(TryOnOtherThread(name));
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.False(owner.WaitForActivation(stop.Token));
    }

    [Fact]
    public void DisposedLeaseCannotBeUsedAndCanBeDisposedTwice()
    {
        string name = NewName();
        using var owner = DesktopInstanceGate.TryAcquireNamed(name);
        Assert.NotNull(owner);
        owner.Dispose();
        Assert.Throws<ObjectDisposedException>(() => { owner.WaitForActivation(CancellationToken.None); });
        owner.Dispose();
        Assert.True(TryOnOtherThread(name));
    }

    private static string NewName() => @"Local\HadramoutMikroTik.Test." + Guid.NewGuid().ToString("N");

    private static bool TryOnOtherThread(string name)
    {
        bool acquired = false;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var other = DesktopInstanceGate.TryAcquireNamed(name);
                acquired = other is not null;
            }
            catch (Exception ex) { failure = ex; }
        }) { IsBackground = true };
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(5)));
        Assert.Null(failure);
        return acquired;
    }
}
