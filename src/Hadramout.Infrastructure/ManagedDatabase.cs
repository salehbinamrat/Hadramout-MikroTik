using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Hadramout.Infrastructure;

/// <summary>
/// Owns the exclusive application database session. All application access must finish
/// before disposal; callers must not retain connections, background tasks or paths for later writes.
/// </summary>
public sealed class ManagedDatabaseSession : IDisposable
{
    private FileStream? gate;
    private readonly object operationLock = new();
    private bool disposeRequested;
    private bool qualificationActive;
    public Guid Generation { get; }
    public string DatabasePath { get; }

    internal ManagedDatabaseSession(FileStream gate, Guid generation, string path)
    {
        this.gate = gate;
        Generation = generation;
        DatabasePath = path;
    }

    // A qualification operation retains the generation gate until its local
    // commit and stream cleanup finish, even if its owner disposes the session.
    // This is cooperative admission, not authorization for arbitrary DB writers.
    internal IDisposable AcquireQualificationOperation(Guid expectedGeneration)
    {
        lock (operationLock)
        {
            ObjectDisposedException.ThrowIf(disposeRequested || gate is null, this);
            if (expectedGeneration == Guid.Empty || Generation != expectedGeneration)
                throw new InvalidOperationException("Managed database generation differs; review required.");
            if (qualificationActive)
                throw new InvalidOperationException("A managed qualification operation is already running.");
            qualificationActive = true;
            return new QualificationLease(this);
        }
    }

    private void ReleaseQualificationOperation()
    {
        lock (operationLock)
        {
            qualificationActive = false;
            if (disposeRequested)
            {
                gate?.Dispose();
                gate = null;
            }
        }
    }

    private sealed class QualificationLease(ManagedDatabaseSession owner) : IDisposable
    {
        private ManagedDatabaseSession? session = owner;
        public void Dispose() => Interlocked.Exchange(ref session, null)?.ReleaseQualificationOperation();
    }

    public void Dispose()
    {
        lock (operationLock)
        {
            disposeRequested = true;
            if (!qualificationActive)
            {
                gate?.Dispose();
                gate = null;
            }
        }
    }
}

public sealed record ManagedRestoreResult(Guid Generation, ProtectedRestoreReceipt Receipts,
    IReadOnlyList<RestoreCredentialStatus> Credentials);

/// <summary>
/// Windows local managed database generations. Never overwrites or deletes an existing DB.
/// The exclusive gate is cooperative: all live application access must use OpenSession.
/// Not intended for shared/network paths or direct writers outside the managed application.
/// </summary>
[SupportedOSPlatform("windows")]
public static class ManagedDatabase
{
    private const string PointerName = "active-generation";
    private const string GateName = "database-session.lock";

    public static ManagedDatabaseSession OpenApplicationSession(Action<ManagedStartupStage>? progress = null)
    {
        progress?.Invoke(ManagedStartupStage.KnownFolder);
        string parent = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(parent))
            throw new InvalidOperationException("Local application data directory is unavailable.");
        return OpenApplicationSessionAt(parent, progress);
    }

    // Also used by isolated startup tests; production uses the Windows known folder.
    internal static ManagedDatabaseSession OpenApplicationSessionAt(string parent,
        Action<ManagedStartupStage>? progress = null)
    {
        progress?.Invoke(ManagedStartupStage.LocalVolume);
        parent = ValidateRoot(parent);
        string volume = Path.GetPathRoot(parent) ?? throw new IOException("Managed storage volume is unavailable.");
        if (new DriveInfo(volume).DriveType != DriveType.Fixed)
            throw new IOException("Managed storage requires a local fixed drive.");
        for (DirectoryInfo? directory = new DirectoryInfo(parent); directory is not null; directory = directory.Parent)
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Managed storage must not traverse a reparse point.");

        string root = Path.Combine(parent, "HadramoutMikroTik.Data");
        progress?.Invoke(ManagedStartupStage.PrivateDirectory);
        DatabaseBackup.EnsurePrivateWindowsDirectory(root);
        return OpenSessionCore(root, progress);
    }

    public static ManagedDatabaseSession OpenSession(string root) => OpenSessionCore(root, null);

    private static ManagedDatabaseSession OpenSessionCore(string root, Action<ManagedStartupStage>? progress)
    {
        progress?.Invoke(ManagedStartupStage.SessionLock);
        root = ValidateRoot(root);
        var gate = Acquire(root);
        try
        {
            progress?.Invoke(ManagedStartupStage.ActivePointer);
            string pointer = Path.Combine(root, PointerName);
            Guid id;
            if (File.Exists(pointer))
                id = ReadPointer(root);
            else
            {
                // Never silently initialize over an interrupted setup or missing pointer.
                if (Directory.Exists(pointer) || Directory.EnumerateFileSystemEntries(root, "generation-*.db").Any())
                    throw new InvalidDataException("Active database pointer is missing; explicit recovery is required.");
                id = Guid.NewGuid();
                string path = GenerationPath(root, id);
                progress?.Invoke(ManagedStartupStage.InitialWorkspace);
                string workspace = DatabaseBackup.CreatePrivateWorkspace(root);
                try
                {
                    progress?.Invoke(ManagedStartupStage.InitialDatabase);
                    string staged = Path.Combine(workspace, "initial.db");
                    using (var c = DatabaseStore.Open(staged))
                        DatabaseBackup.MakeStandalone(c);
                    DatabaseBackup.ValidateSnapshot(staged);
                    progress?.Invoke(ManagedStartupStage.PublishInitialGeneration);
                    DatabaseBackup.PublishStandalone(staged, path);
                    progress?.Invoke(ManagedStartupStage.PublishInitialPointer);
                    WritePointer(root, id, replace: false);
                }
                finally { Directory.Delete(workspace, recursive: true); }
            }
            progress?.Invoke(ManagedStartupStage.ExistingGeneration);
            string active = GenerationPath(root, id);
            RequireRegularFile(active);
            using (var c = DatabaseBackup.OpenRaw(active, Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly))
                DatabaseBackup.ValidateConnection(c, fullIntegrityCheck: false, allowLegacyVersion: true);
            progress?.Invoke(ManagedStartupStage.OpenAndUpgrade);
            using (var c = DatabaseStore.OpenExisting(active))
                DatabaseBackup.ValidateConnection(c, fullIntegrityCheck: false);
            return new ManagedDatabaseSession(gate, id, active);
        }
        catch
        {
            gate.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Requires a closed managed session, explicit expected generation, trusted backup,
    /// and a verified fresh precaution. No active generation file is overwritten.
    /// </summary>
    public static ManagedRestoreResult ActivateRestore(string root, Guid expectedGeneration,
        string encryptedPath, string precautionPath, ReadOnlySpan<byte> backupPassword,
        ReadOnlySpan<byte> precautionPassword, bool allowUnavailableCredentials)
    {
        root = ValidateRoot(root);
        using var gate = Acquire(root);
        Guid current = ReadPointer(root);
        if (current != expectedGeneration)
            throw new InvalidOperationException("The active database generation changed; review the restore request again.");

        string currentPath = GenerationPath(root, current);
        RequireRegularFile(currentPath);
        Guid next = Guid.NewGuid();
        string candidate = GenerationPath(root, next);

        // Current history and the precaution are captured under the same exclusive managed gate.
        var receipts = EncryptedDatabaseBackup.PrepareWithPrecaution(currentPath, encryptedPath,
            candidate, precautionPath, backupPassword, precautionPassword);
        UserManager6CreateJournal.RequireEquivalentForRestore(currentPath, candidate);
        RouterTargetStore.RequireEquivalentForRestore(currentPath, candidate);
        UserManager6CreateJournal.RequireEquivalentIntentsForRestore(currentPath, candidate);
        UserManager6VoucherSecretStore.RequireEquivalentForRestore(currentPath, candidate);
        UserManager6CreateJournal.RequireEquivalentEvidenceForRestore(currentPath, candidate);
        UserManager6CreateJournal.RequireEquivalentRecoveryForRestore(currentPath, candidate);
        UserManager6CreateJournal.RequireEquivalentProfileLinksForRestore(currentPath, candidate);
        UserManager7CreateIntentStore.RequireEquivalentForRestore(currentPath, candidate);
        UserManager7VoucherSecretStore.RequireEquivalentForRestore(currentPath, candidate);
        UserManager7CreateClaimStore.RequireEquivalentForRestore(currentPath, candidate);
        UserManager7CreateClaimStore.RequireEquivalentAcknowledgementsForRestore(currentPath, candidate);
        UserManager7CreateClaimStore.RequireEquivalentDisabledObservationsForRestore(currentPath, candidate);
        UserManager7CreateClaimStore.RequireEquivalentRecoveryForRestore(currentPath, candidate);
        UserManager7ProfileLinkJournal.RequireEquivalentForRestore(currentPath, candidate);
        UserManager7ProfileLinkJournal.RequireEquivalentAcknowledgementsForRestore(currentPath, candidate);
        UserManager7ProfileLinkJournal.RequireEquivalentLinkObservationsForRestore(currentPath, candidate);
        UserManager7ProfileLinkJournal.RequireEquivalentLinkRecoveryForRestore(currentPath, candidate);
        UserManager7ExpectedPolicyStore.RequireEquivalentForRestore(currentPath, candidate);
        UserManager7ExpectedGroupPolicyStore.RequireEquivalentForRestore(currentPath, candidate);
        UserManager7ExpectedIndividualPolicyStore.RequireEquivalentForRestore(currentPath, candidate);
        UserManager7ActivationPreparationStore.RequireEquivalentForRestore(currentPath, candidate);
        UserManager7ActivationQualificationClaimStore.RequireEquivalentForRestore(currentPath, candidate);
        UserManager7ReviewChallengeStore.RequireEquivalentForRestore(currentPath, candidate);
        UserManager7ReviewedActivationClaimStore.RequireEquivalentForRestore(currentPath, candidate);
        HotspotCreateIntentStore.RequireEquivalentForRestore(currentPath, candidate);
        HotspotVoucherCredentialStore.RequireEquivalentForRestore(currentPath, candidate);
        HotspotCreateClaimStore.RequireEquivalentForRestore(currentPath, candidate);
        HotspotCreateClaimStore.RequireEquivalentServerScopesForRestore(currentPath, candidate);
        HotspotCreateClaimStore.RequireEquivalentAcknowledgementsForRestore(currentPath, candidate);
        HotspotCreateClaimStore.RequireEquivalentDisabledObservationsForRestore(currentPath, candidate);
        HotspotCreateClaimStore.RequireEquivalentCreationRecoveriesForRestore(currentPath, candidate);
        PppoeDisableJournalStore.RequireEquivalentForRestore(currentPath, candidate);
        OrdinaryApiTargetStore.RequireEquivalentForRestore(currentPath, candidate);
        OrdinaryApiCredentialBinding.RequireEquivalentForRestore(currentPath, candidate);
        PppoeCreateIntentStore.RequireEquivalentForRestore(currentPath, candidate);
        PppoeCreateClaimStore.RequireEquivalentForRestore(currentPath, candidate);
        PppoeCreateAcknowledgementStore.RequireEquivalentForRestore(currentPath, candidate);
        var statuses = RestoreCredentialInspector.Inspect(candidate);
        if (!allowUnavailableCredentials && statuses.Any(s => s.State == RestoreCredentialState.Unavailable))
            throw new InvalidOperationException("Restored credentials require explicit review before activation.");

        DatabaseBackup.ValidateSnapshot(candidate);
        using (var stream = File.OpenRead(candidate))
        {
            if (stream.Length != receipts.Candidate.Bytes ||
                !CryptographicOperations.FixedTimeEquals(SHA256.HashData(stream),
                    Convert.FromHexString(receipts.Candidate.Sha256)))
                throw new InvalidDataException("Prepared database changed before activation.");
        }

        // Only the small pointer is replaced. Failed/uncertain operations retain both DBs.
        WritePointer(root, next, replace: true);
        return new ManagedRestoreResult(next, receipts, statuses);
    }

    private static string ValidateRoot(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        if (!Path.IsPathFullyQualified(root)) throw new ArgumentException("Absolute managed root required.", nameof(root));
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("Managed database root does not exist.");
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Managed root must not be a reparse point.");
        return root;
    }

    private static FileStream Acquire(string root)
    {
        string path = Path.Combine(root, GateName);
        if (File.Exists(path)) RequireRegularFile(path);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private static string GenerationPath(string root, Guid id) =>
        Path.Combine(root, "generation-" + id.ToString("N") + ".db");

    private static Guid ReadPointer(string root)
    {
        string path = Path.Combine(root, PointerName);
        RequireRegularFile(path);
        using var input = File.OpenRead(path);
        if (input.Length != 32) throw new InvalidDataException("Invalid active database pointer.");
        Span<byte> bytes = stackalloc byte[32];
        input.ReadExactly(bytes);
        string text = Encoding.ASCII.GetString(bytes);
        if (!Guid.TryParseExact(text, "N", out var id) || id == Guid.Empty || text != id.ToString("N"))
            throw new InvalidDataException("Invalid active database pointer.");
        return id;
    }

    private static void WritePointer(string root, Guid id, bool replace)
    {
        string pointer = Path.Combine(root, PointerName);
        string workspace = DatabaseBackup.CreatePrivateWorkspace(root);
        string staged = Path.Combine(workspace, "pointer.tmp");
        try
        {
            using (var stream = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(Encoding.ASCII.GetBytes(id.ToString("N")));
                stream.Flush(flushToDisk: true);
            }
            if (replace)
            {
                RequireRegularFile(pointer);
                File.Replace(staged, pointer, null);
            }
            else File.Move(staged, pointer, overwrite: false);
        }
        finally { Directory.Delete(workspace, recursive: true); }
    }

    private static void RequireRegularFile(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("Required managed database file is missing.");
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("Managed database file must be a regular file.");
    }
}
