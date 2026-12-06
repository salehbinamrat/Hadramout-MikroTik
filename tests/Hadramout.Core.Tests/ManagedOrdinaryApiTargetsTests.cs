using System.Runtime.Versioning;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed partial class DatabaseDurabilityTests
{
    [Theory]
    [InlineData("enroll")]
    [InlineData("missing")]
    [InlineData("wrong-generation")]
    [InlineData("empty-generation")]
    [InlineData("busy")]
    [InlineData("disposed")]
    [InlineData("cancelled")]
    [InlineData("conflicting-target")]
    [SupportedOSPlatform("windows")]
    public void ManagedOrdinaryApiEnrollmentRequiresActiveGeneration(string scenario)
    {
        using var file = new TestFile();
        string root = Path.GetDirectoryName(file.Path)!;
        using var session = ManagedDatabase.OpenSession(root);
        Guid generation = session.Generation;
        Guid router = SeedPppoeJournalRouter(session.DatabasePath);
        var target = OrdinaryApiTargetContract.Create(router, "192.168.1.1");
        var service = new ManagedOrdinaryApiTargets(session);
        var store = new OrdinaryApiTargetStore(session.DatabasePath);
        if (scenario == "enroll")
        {
            Assert.True(service.Enroll(generation, target));
            Assert.False(service.Enroll(generation, target));
            Assert.Equal(target, service.Read(generation, router));
        }
        else if (scenario == "missing")
            Assert.Null(service.Read(generation, router));
        else if (scenario == "busy")
        {
            using var lease = session.AcquireQualificationOperation(generation);
            Assert.Throws<InvalidOperationException>(() => service.Enroll(generation, target));
            Assert.Throws<InvalidOperationException>(() => service.Read(generation, router));
        }
        else if (scenario == "disposed")
        {
            session.Dispose();
            Assert.Throws<ObjectDisposedException>(() => service.Enroll(generation, target));
            Assert.Throws<ObjectDisposedException>(() => service.Read(generation, router));
        }
        else if (scenario == "cancelled")
        {
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() => service.Enroll(generation, target, cancel.Token));
            Assert.ThrowsAny<OperationCanceledException>(() => service.Read(generation, router, cancel.Token));
        }
        else if (scenario == "conflicting-target")
        {
            Assert.True(service.Enroll(generation, target));
            Assert.Throws<InvalidOperationException>(() => service.Enroll(generation,
                OrdinaryApiTargetContract.Create(router, "192.168.1.2")));
            Assert.Equal(target, service.Read(generation, router));
        }
        else
        {
            Guid wrong = scenario == "empty-generation" ? Guid.Empty : Guid.NewGuid();
            Assert.Throws<InvalidOperationException>(() => service.Enroll(wrong, target));
            Assert.Throws<InvalidOperationException>(() => service.Read(wrong, router));
        }
        Assert.Equal(scenario is "enroll" or "conflicting-target" ? target : null, store.Read(router));
        if (scenario != "disposed")
        {
            using var released = session.AcquireQualificationOperation(generation);
        }
    }

    [Theory]
    [InlineData("match")]
    [InlineData("missing-target")]
    [InlineData("wrong-host")]
    [InlineData("wrong-port")]
    [InlineData("wrong-generation")]
    [InlineData("cancelled")]
    [SupportedOSPlatform("windows")]
    public void ManagedOrdinaryApiJournalPreparationRequiresExplicitEnrollment(string scenario)
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        Guid generation = session.Generation;
        Guid router = SeedPppoeJournalRouter(session.DatabasePath);
        var target = OrdinaryApiTargetContract.Create(router, "192.168.1.1");
        var service = new ManagedOrdinaryApiTargets(session);
        if (scenario != "missing-target") Assert.True(service.Enroll(generation, target));
        var intent = PppoeDisableIntent.Prepare(Guid.NewGuid(), router,
            scenario == "wrong-host" ? "192.168.1.2" : target.Host,
            scenario == "wrong-port" ? 9000 : target.Port,
            new(PppoeDisablePreflightState.NoVisibleSessionConflict,
                new("*A1", "lab-user", "lab-plan", "pppoe", false)));
        using var cancel = new CancellationTokenSource();
        if (scenario == "cancelled") cancel.Cancel();
        if (scenario == "match")
        {
            var row = service.PrepareDisable(generation, intent);
            Assert.Equal(PppoeDisableJournalRow.FromIntent(intent), row);
        }
        else if (scenario == "cancelled")
            Assert.ThrowsAny<OperationCanceledException>(() =>
                service.PrepareDisable(generation, intent, cancel.Token));
        else
            Assert.Throws<InvalidOperationException>(() => service.PrepareDisable(
                scenario == "wrong-generation" ? Guid.NewGuid() : generation, intent));
        Assert.Equal(scenario == "match" ? PppoeDisableJournalRow.FromIntent(intent) : null,
            new PppoeDisableJournalStore(session.DatabasePath).Read(intent.OperationId));
        using var released = session.AcquireQualificationOperation(generation);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void ManagedOrdinaryApiBindingRejectsUnenrolledRetainedHistoryUntilExplicitEnrollment()
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        var service = new ManagedOrdinaryApiTargets(session);
        Guid router = SeedPppoeJournalRouter(session.DatabasePath);
        var intent = PppoeJournalIntent(router);
        var retained = new PppoeDisableJournalStore(session.DatabasePath).Prepare(intent);
        Assert.Throws<InvalidOperationException>(() => service.ReadBoundDisable(session.Generation, retained.OperationId));
        Assert.True(service.Enroll(session.Generation, OrdinaryApiTargetContract.Create(router, intent.Host, intent.Port)));
        Assert.Equal(retained, service.ReadBoundDisable(session.Generation, retained.OperationId));
        Assert.Null(service.ReadBoundDisable(session.Generation, Guid.NewGuid()));
    }
}
