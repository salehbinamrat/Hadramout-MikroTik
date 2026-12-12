using System.Runtime.Versioning;
using Hadramout.Core;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed partial class DatabaseDurabilityTests
{
    [Theory]
    [InlineData(BackendKind.Hotspot)]
    [InlineData(BackendKind.UserManager6)]
    [InlineData(BackendKind.UserManager7)]
    [SupportedOSPlatform("windows")]
    public void PlanPreviewAssignmentsIsolateSameNamedPlansAndRestoreFullDesign(BackendKind kind)
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        var (first, other) = SeedLocalAdminRouters(session);
        var generation = session.Generation;
        var id = LocalWorkspaceAdministration.CreatePlan(session, generation, first, kind, "same");
        var otherId = LocalWorkspaceAdministration.CreatePlan(session, generation, other, kind, "same");
        var rows = LocalWorkspaceCatalog.Read(session, generation, false);
        var a = Assert.Single(rows, r => r.PlanId == id);
        var b = Assert.Single(rows, r => r.PlanId == otherId);
        string directory = Path.GetDirectoryName(session.DatabasePath)!;
        var design = new VoucherPreviewTemplate(PreviewPaperKind.A4, false, 48, 30, 3, 3);
        var alternative = new VoucherPreviewTemplate(PreviewPaperKind.A5, true, 40, 20, 2, 1);
        new LocalVoucherPreviewTemplateStore(directory, 2).SaveDesign(design, new(1, 1, [0, 0, 255, 255]));
        new LocalVoucherPreviewTemplateStore(directory, 3).Save(alternative);
        Assert.Equal(PlanPreviewTemplateState.Unassigned, LocalPlanPreviewTemplates.Read(session, generation, first, a.BackendId, id).State);
        LocalPlanPreviewTemplates.Assign(session, generation, first, a.BackendId, id, 2);
        LocalPlanPreviewTemplates.Assign(session, generation, other, b.BackendId, otherId, 3);
        var loaded = LocalPlanPreviewTemplates.Read(session, generation, first, a.BackendId, id);
        Assert.Equal(PlanPreviewTemplateState.Loaded, loaded.State);
        Assert.Equal(2, loaded.Slot);
        Assert.Equal(design, loaded.Design!.Template);
        Assert.Equal(new byte[] { 0, 0, 255, 255 }, loaded.Design.Artwork!.Pixels);
        Assert.Equal(alternative, LocalPlanPreviewTemplates.Read(session, generation, other, b.BackendId, otherId).Design!.Template);
        Assert.Throws<InvalidOperationException>(() => LocalPlanPreviewTemplates.Assign(session, generation, first, a.BackendId, id, 4));
        Assert.Equal(2, LocalPlanPreviewTemplates.Read(session, generation, first, a.BackendId, id).Slot);
        Assert.Throws<InvalidOperationException>(() => LocalPlanPreviewTemplates.Read(session, generation, other, a.BackendId, id));
        Assert.Throws<InvalidOperationException>(() => LocalPlanPreviewTemplates.Assign(session, Guid.NewGuid(), first, a.BackendId, id, 3));
        LocalPlanPreviewTemplates.Assign(session, generation, first, a.BackendId, id, 3);
        Assert.Equal(3, LocalPlanPreviewTemplates.Read(session, generation, first, a.BackendId, id).Slot);
        Assert.Equal(3, LocalPlanPreviewTemplates.Read(session, generation, other, b.BackendId, otherId).Slot);
        Assert.Equal(0L, LocalWorkspaceInventory.Read(session, generation).ReservedNames);
        Assert.Empty(LocalWorkspaceCatalog.Read(session, generation, true));
    }

    [Theory]
    [InlineData(BackendKind.Hotspot)]
    [InlineData(BackendKind.UserManager6)]
    [InlineData(BackendKind.UserManager7)]
    [SupportedOSPlatform("windows")]
    public void PlanPreviewUnassignClearsOnlyTheExactPlanAndKeepsSharedDesign(BackendKind kind)
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        var (first, other) = SeedLocalAdminRouters(session);
        var generation = session.Generation;
        var id = LocalWorkspaceAdministration.CreatePlan(session, generation, first, kind, "same");
        var otherId = LocalWorkspaceAdministration.CreatePlan(session, generation, other, kind, "same");
        var rows = LocalWorkspaceCatalog.Read(session, generation, false);
        var a = Assert.Single(rows, r => r.PlanId == id);
        var b = Assert.Single(rows, r => r.PlanId == otherId);
        string directory = Path.GetDirectoryName(session.DatabasePath)!;
        var design = new VoucherPreviewTemplate(PreviewPaperKind.A4, false, 48, 30, 3, 3);
        var store = new LocalVoucherPreviewTemplateStore(directory, 2);
        store.SaveDesign(design, new(1, 1, [0, 0, 255, 255]));
        LocalPlanPreviewTemplates.Assign(session, generation, first, a.BackendId, id, 2);
        LocalPlanPreviewTemplates.Assign(session, generation, other, b.BackendId, otherId, 2);
        Assert.Throws<InvalidOperationException>(() => LocalPlanPreviewTemplates.Unassign(session, generation, other, a.BackendId, id));
        Assert.Throws<InvalidOperationException>(() => LocalPlanPreviewTemplates.Unassign(session, Guid.NewGuid(), first, a.BackendId, id));
        Assert.Equal(2, LocalPlanPreviewTemplates.Read(session, generation, first, a.BackendId, id).Slot);

        // A damaged link can be cleared without loading or editing the saved slot.
        File.WriteAllBytes(LocalPlanPreviewTemplates.AssignmentPath(directory, first, a.BackendId, id), [0]);
        LocalPlanPreviewTemplates.Unassign(session, generation, first, a.BackendId, id);
        LocalPlanPreviewTemplates.Unassign(session, generation, first, a.BackendId, id);
        Assert.Equal(PlanPreviewTemplateState.Unassigned, LocalPlanPreviewTemplates.Read(session, generation, first, a.BackendId, id).State);
        Assert.Equal(2, LocalPlanPreviewTemplates.Read(session, generation, other, b.BackendId, otherId).Slot);
        Assert.Equal(design, store.LoadDesign().Template);
        Assert.Equal(new byte[] { 0, 0, 255, 255 }, store.LoadDesign().Artwork!.Pixels);
        Assert.Equal(2, LocalWorkspaceCatalog.Read(session, generation, false).Count(r => r.PlanId == id || r.PlanId == otherId));
        Assert.Equal(0L, LocalWorkspaceInventory.Read(session, generation).ReservedNames);
    }

    [Theory]
    [InlineData(BackendKind.Hotspot)]
    [InlineData(BackendKind.UserManager6)]
    [InlineData(BackendKind.UserManager7)]
    [SupportedOSPlatform("windows")]
    public void PlanPreviewAssignmentAndUnlinkSurviveCleanWorkspaceReopen(BackendKind kind)
    {
        using var file = new TestFile();
        string directory = Path.GetDirectoryName(file.Path)!;
        Guid first, other, aPlan, bPlan, aBackend, bBackend;
        var design = new VoucherPreviewTemplate(PreviewPaperKind.A4, false, 48, 30, 3, 3);
        byte[] pixels = [0, 0, 255, 255];
        using (var session = ManagedDatabase.OpenSession(directory))
        {
            (first, other) = SeedLocalAdminRouters(session);
            var generation = session.Generation;
            aPlan = LocalWorkspaceAdministration.CreatePlan(session, generation, first, kind, "same");
            bPlan = LocalWorkspaceAdministration.CreatePlan(session, generation, other, kind, "same");
            var rows = LocalWorkspaceCatalog.Read(session, generation, false);
            aBackend = Assert.Single(rows, r => r.PlanId == aPlan).BackendId;
            bBackend = Assert.Single(rows, r => r.PlanId == bPlan).BackendId;
            new LocalVoucherPreviewTemplateStore(directory, 2).SaveDesign(design, new(1, 1, pixels));
            LocalPlanPreviewTemplates.Assign(session, generation, first, aBackend, aPlan, 2);
            LocalPlanPreviewTemplates.Assign(session, generation, other, bBackend, bPlan, 2);
        }

        using (var reopened = ManagedDatabase.OpenSession(directory))
        {
            var generation = reopened.Generation;
            var restored = LocalPlanPreviewTemplates.Read(reopened, generation, first, aBackend, aPlan);
            Assert.Equal(PlanPreviewTemplateState.Loaded, restored.State);
            Assert.Equal(2, restored.Slot);
            Assert.Equal(design, restored.Design!.Template);
            Assert.Equal(pixels, restored.Design.Artwork!.Pixels);
            LocalPlanPreviewTemplates.Unassign(reopened, generation, first, aBackend, aPlan);
        }

        using var final = ManagedDatabase.OpenSession(directory);
        var finalGeneration = final.Generation;
        var unassigned = LocalPlanPreviewTemplates.Read(final, finalGeneration, first, aBackend, aPlan);
        Assert.Equal(PlanPreviewTemplateState.Unassigned, unassigned.State);
        Assert.Null(unassigned.Slot);
        Assert.Null(unassigned.Design);
        var preserved = LocalPlanPreviewTemplates.Read(final, finalGeneration, other, bBackend, bPlan);
        Assert.Equal(PlanPreviewTemplateState.Loaded, preserved.State);
        Assert.Equal(2, preserved.Slot);
        Assert.Equal(design, preserved.Design!.Template);
        Assert.Equal(pixels, preserved.Design.Artwork!.Pixels);
        var remaining = LocalWorkspaceCatalog.Read(final, finalGeneration, false);
        Assert.Single(remaining, r => r.PlanId == aPlan && r.BackendId == aBackend);
        Assert.Single(remaining, r => r.PlanId == bPlan && r.BackendId == bBackend);
        Assert.Equal(0L, LocalWorkspaceInventory.Read(final, finalGeneration).ReservedNames);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void PlanPreviewDoesNotFallbackWhenAssignmentOrSavedTemplateIsInvalid()
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        var (first, _) = SeedLocalAdminRouters(session);
        var generation = session.Generation;
        var id = LocalWorkspaceAdministration.CreatePlan(session, generation, first, BackendKind.Hotspot, "plan");
        var row = Assert.Single(LocalWorkspaceCatalog.Read(session, generation, false));
        string directory = Path.GetDirectoryName(session.DatabasePath)!;
        var design = new VoucherPreviewTemplate(PreviewPaperKind.A4, false, 48, 30, 3, 3);
        new LocalVoucherPreviewTemplateStore(directory).Save(design);
        new LocalVoucherPreviewTemplateStore(directory, 1).Save(design);
        LocalPlanPreviewTemplates.Assign(session, generation, first, row.BackendId, id, 1);
        string assignment = LocalPlanPreviewTemplates.AssignmentPath(directory, first, row.BackendId, id);
        byte[] good = File.ReadAllBytes(assignment);
        foreach (byte[] bad in new[] { new byte[] { 1, 2, 254 }, new byte[] { 1 }, new byte[] { 1, 1, 254, 0 } })
        {
            File.WriteAllBytes(assignment, bad);
            var rejected = LocalPlanPreviewTemplates.Read(session, generation, first, row.BackendId, id);
            Assert.Equal(PlanPreviewTemplateState.InvalidAssignment, rejected.State);
            Assert.Null(rejected.Design);
            Assert.Equal(bad, File.ReadAllBytes(assignment));
        }
        File.WriteAllBytes(assignment, good);
        string template = Path.Combine(directory, "voucher-preview-template-01.json");
        File.WriteAllBytes(template, [1, 2, 3]);
        Assert.Equal(PlanPreviewTemplateState.InvalidTemplate,
            LocalPlanPreviewTemplates.Read(session, generation, first, row.BackendId, id).State);
        File.Delete(template);
        var missing = LocalPlanPreviewTemplates.Read(session, generation, first, row.BackendId, id);
        Assert.Equal(PlanPreviewTemplateState.MissingTemplate, missing.State);
        Assert.Equal(1, missing.Slot);
        Assert.Null(missing.Design);
        Assert.Equal(good, File.ReadAllBytes(assignment));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void PlanPreviewRejectsPppoeWrongScopeAndInvalidSlot()
    {
        using var file = new TestFile();
        using var session = ManagedDatabase.OpenSession(Path.GetDirectoryName(file.Path)!);
        var (first, _) = SeedLocalAdminRouters(session);
        var generation = session.Generation;
        var id = LocalWorkspaceAdministration.CreatePlan(session, generation, first, BackendKind.Pppoe, "pppoe");
        var row = Assert.Single(LocalWorkspaceCatalog.Read(session, generation, false));
        Assert.Throws<InvalidOperationException>(() => LocalPlanPreviewTemplates.Read(session, generation, first, row.BackendId, id));
        Assert.Throws<ArgumentOutOfRangeException>(() => LocalPlanPreviewTemplates.Assign(session, generation, first, row.BackendId, id, 9));
        Assert.Throws<InvalidOperationException>(() => LocalPlanPreviewTemplates.Unassign(session, generation, first, row.BackendId, id));
        Assert.Throws<ArgumentException>(() => LocalPlanPreviewTemplates.Read(session, generation, first, row.BackendId, Guid.Empty));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(session.DatabasePath)!, "plan-preview-*.slot"));
    }
}
