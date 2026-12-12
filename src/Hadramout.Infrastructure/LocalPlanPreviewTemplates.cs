using System.Runtime.Versioning;
using Hadramout.Core;
using Microsoft.Data.Sqlite;

namespace Hadramout.Infrastructure;

public enum PlanPreviewTemplateState { Unassigned, InvalidAssignment, MissingTemplate, InvalidTemplate, Loaded }
public sealed record PlanPreviewTemplateResult(PlanPreviewTemplateState State, int? Slot,
    VoucherPreviewDesignLoadResult? Design);

// Local design preference, not a remote profile, batch snapshot, or issuance setting.
// All operations re-check exact plan scope under the managed generation gate.
[SupportedOSPlatform("windows")]
public static class LocalPlanPreviewTemplates
{
    public static void Assign(ManagedDatabaseSession session, Guid expectedGeneration,
        Guid routerId, Guid backendId, Guid planId, int slot)
    {
        if (slot is < 0 or > LocalVoucherPreviewTemplateStore.MaxAdditionalSlots)
            throw new ArgumentOutOfRangeException(nameof(slot));
        ValidateScope(routerId, backendId, planId);
        ArgumentNullException.ThrowIfNull(session);
        using var gate = session.AcquireQualificationOperation(expectedGeneration);
        using var connection = DatabaseBackup.OpenRaw(session.DatabasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(connection);
        RequirePlan(connection, routerId, backendId, planId);
        string directory = Path.GetDirectoryName(session.DatabasePath) ?? throw new InvalidOperationException();
        var loaded = new LocalVoucherPreviewTemplateStore(directory, slot).LoadDesign();
        if (loaded.State != VoucherPreviewTemplateLoadState.Loaded || loaded.Template is null)
            throw new InvalidOperationException("The selected design is not saved or is invalid.");
        string path = AssignmentPath(directory, routerId, backendId, planId);
        string stage = Path.Combine(directory, $".plan-preview-{Guid.NewGuid():N}.tmp");
        bool owns = false;
        try
        {
            using (var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                owns = true;
                output.WriteByte(1); // format version
                output.WriteByte((byte)slot);
                output.WriteByte((byte)(slot ^ 0xff));
                output.Flush(flushToDisk: true);
            }
            File.Move(stage, path, overwrite: true);
            owns = false;
        }
        finally
        {
            if (owns)
            {
                try { File.Delete(stage); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    public static void Unassign(ManagedDatabaseSession session, Guid expectedGeneration,
        Guid routerId, Guid backendId, Guid planId)
    {
        ValidateScope(routerId, backendId, planId);
        ArgumentNullException.ThrowIfNull(session);
        using var gate = session.AcquireQualificationOperation(expectedGeneration);
        using var connection = DatabaseBackup.OpenRaw(session.DatabasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(connection);
        RequirePlan(connection, routerId, backendId, planId);
        string directory = Path.GetDirectoryName(session.DatabasePath) ?? throw new InvalidOperationException();
        // The slot and its design are intentionally not read or modified. File.Delete is
        // idempotent for an absent assignment and surfaces I/O errors to the caller.
        File.Delete(AssignmentPath(directory, routerId, backendId, planId));
    }

    public static PlanPreviewTemplateResult Read(ManagedDatabaseSession session, Guid expectedGeneration,
        Guid routerId, Guid backendId, Guid planId)
    {
        ValidateScope(routerId, backendId, planId);
        ArgumentNullException.ThrowIfNull(session);
        using var gate = session.AcquireQualificationOperation(expectedGeneration);
        using var connection = DatabaseBackup.OpenRaw(session.DatabasePath, SqliteOpenMode.ReadOnly);
        DatabaseBackup.RequireIdentity(connection);
        RequirePlan(connection, routerId, backendId, planId);
        string directory = Path.GetDirectoryName(session.DatabasePath) ?? throw new InvalidOperationException();
        string path = AssignmentPath(directory, routerId, backendId, planId);
        int slot;
        try
        {
            using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            int version = source.ReadByte();
            slot = source.ReadByte();
            if (version != 1 || slot < 0 || slot > LocalVoucherPreviewTemplateStore.MaxAdditionalSlots ||
                source.ReadByte() != (slot ^ 0xff) || source.ReadByte() != -1)
                return new(PlanPreviewTemplateState.InvalidAssignment, null, null);
        }
        catch (FileNotFoundException) { return new(PlanPreviewTemplateState.Unassigned, null, null); }
        catch (DirectoryNotFoundException) { return new(PlanPreviewTemplateState.Unassigned, null, null); }

        var design = new LocalVoucherPreviewTemplateStore(directory, slot).LoadDesign();
        return design.State switch
        {
            VoucherPreviewTemplateLoadState.Loaded when design.Template is not null =>
                new(PlanPreviewTemplateState.Loaded, slot, design),
            VoucherPreviewTemplateLoadState.Missing => new(PlanPreviewTemplateState.MissingTemplate, slot, null),
            _ => new(PlanPreviewTemplateState.InvalidTemplate, slot, null)
        };
    }

    internal static string AssignmentPath(string directory, Guid routerId, Guid backendId, Guid planId) =>
        Path.Combine(directory, $"plan-preview-{routerId:N}-{backendId:N}-{planId:N}.slot");

    private static void ValidateScope(Guid routerId, Guid backendId, Guid planId)
    {
        if (routerId == Guid.Empty || backendId == Guid.Empty || planId == Guid.Empty)
            throw new ArgumentException("Exact local plan scope required.");
    }

    private static void RequirePlan(SqliteConnection connection, Guid routerId, Guid backendId, Guid planId)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT b.Kind FROM plans p JOIN backends b ON b.Id=p.BackendId
            WHERE p.Id=$plan AND p.BackendId=$backend AND b.RouterId=$router;
            """;
        cmd.Parameters.AddWithValue("$plan", planId);
        cmd.Parameters.AddWithValue("$backend", backendId);
        cmd.Parameters.AddWithValue("$router", routerId);
        if (cmd.ExecuteScalar() is not long kind || (BackendKind)kind is not
            (BackendKind.Hotspot or BackendKind.UserManager6 or BackendKind.UserManager7))
            throw new InvalidOperationException("An exact local voucher service plan is required.");
    }
}
