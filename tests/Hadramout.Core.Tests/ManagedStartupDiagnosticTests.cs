using System.Runtime.Versioning;
using Hadramout.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Hadramout.Core.Tests;

[SupportedOSPlatform("windows")]
public sealed class ManagedStartupDiagnosticTests
{
    [Fact]
    public void MissingParentReportsLocalVolumeWithoutCreatingDirectory()
    {
        using var parent = new TempDirectory();
        string absent = Path.Combine(parent.Path, "missing");
        ManagedStartupStage stage = ManagedStartupStage.KnownFolder;
        Assert.Throws<DirectoryNotFoundException>(() => ManagedDatabase.OpenApplicationSessionAt(absent, x => stage = x));
        Assert.Equal(ManagedStartupStage.LocalVolume, stage);
        Assert.False(Directory.Exists(absent));
    }

    [Fact]
    public void ExistingSessionReportsLockAndRetainsGeneration()
    {
        using var parent = new TempDirectory();
        Guid id;
        using (var session = ManagedDatabase.OpenApplicationSessionAt(parent.Path))
        {
            id = session.Generation;
            ManagedStartupStage stage = ManagedStartupStage.KnownFolder;
            Assert.ThrowsAny<IOException>(() => ManagedDatabase.OpenApplicationSessionAt(parent.Path, x => stage = x));
            Assert.Equal(ManagedStartupStage.SessionLock, stage);
        }
        using var reopened = ManagedDatabase.OpenApplicationSessionAt(parent.Path);
        Assert.Equal(id, reopened.Generation);
    }

    [Fact]
    public void BadPointerReportsStageAndNeverReplacesIt()
    {
        using var parent = new TempDirectory();
        string generation;
        using (var session = ManagedDatabase.OpenApplicationSessionAt(parent.Path))
            generation = session.DatabasePath;
        string pointer = Path.Combine(parent.Path, "HadramoutMikroTik.Data", "active-generation");
        File.WriteAllText(pointer, "invalid-pointer");
        byte[] before = File.ReadAllBytes(generation);
        ManagedStartupStage stage = ManagedStartupStage.KnownFolder;
        Assert.Throws<InvalidDataException>(() => ManagedDatabase.OpenApplicationSessionAt(parent.Path, x => stage = x));
        Assert.Equal(ManagedStartupStage.ActivePointer, stage);
        Assert.Equal("invalid-pointer", File.ReadAllText(pointer));
        Assert.Equal(before, File.ReadAllBytes(generation));
    }

    [Fact]
    public void FreshAndReopenedDatabaseWithArabicPathHasExpectedStages()
    {
        using var parent = new TempDirectory();
        string local = Directory.CreateDirectory(Path.Combine(parent.Path, "بيانات اختبار")).FullName;
        var stages = new List<ManagedStartupStage>();
        Guid id;
        using (var first = ManagedDatabase.OpenApplicationSessionAt(local, stages.Add))
            id = first.Generation;
        Assert.Equal(new[] { ManagedStartupStage.LocalVolume, ManagedStartupStage.PrivateDirectory,
            ManagedStartupStage.SessionLock, ManagedStartupStage.ActivePointer, ManagedStartupStage.InitialWorkspace,
            ManagedStartupStage.InitialDatabase, ManagedStartupStage.PublishInitialGeneration,
            ManagedStartupStage.PublishInitialPointer, ManagedStartupStage.ExistingGeneration,
            ManagedStartupStage.OpenAndUpgrade }, stages);
        stages.Clear();
        using var reopened = ManagedDatabase.OpenApplicationSessionAt(local, stages.Add);
        Assert.Equal(id, reopened.Generation);
        Assert.Equal(new[] { ManagedStartupStage.LocalVolume, ManagedStartupStage.PrivateDirectory,
            ManagedStartupStage.SessionLock, ManagedStartupStage.ActivePointer,
            ManagedStartupStage.ExistingGeneration, ManagedStartupStage.OpenAndUpgrade }, stages);
    }

    [Fact]
    public void ReportContainsSafeCodesButNeverRawExceptionMessage()
    {
        var error = new SqliteException("synthetic-secret-path", 14);
        string report = ManagedStartupDiagnostic.Describe(ManagedStartupStage.OpenAndUpgrade, error);
        Assert.Contains("HMK-START/OpenAndUpgrade", report);
        Assert.Contains("SQLite=14/", report);
        Assert.Contains("HRESULT=0x", report);
        Assert.DoesNotContain("synthetic-secret-path", report);
        Assert.True(ManagedStartupDiagnostic.IsExpected(error));
    }

    [Theory]
    [InlineData(ManagedStartupStage.SessionLock, unchecked((int)0x80070020), true)]
    [InlineData(ManagedStartupStage.SessionLock, unchecked((int)0x80070005), false)]
    [InlineData(ManagedStartupStage.OpenAndUpgrade, unchecked((int)0x80070020), false)]
    public void OnlySessionSharingViolationGetsSpecificAdvice(ManagedStartupStage stage, int code, bool expected)
    {
        var error = new IOException("synthetic-private-path", code);
        Assert.Equal(expected, ManagedStartupDiagnostic.IsSessionSharingViolation(stage, error));
        string report = ManagedStartupDiagnostic.Describe(stage, error);
        Assert.Equal(expected, report.Contains("إدارة المهام", StringComparison.Ordinal));
        Assert.DoesNotContain("synthetic-private-path", report);
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("hmk-startup-").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
