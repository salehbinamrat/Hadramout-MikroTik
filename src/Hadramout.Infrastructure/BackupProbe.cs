using Hadramout.Core;
using Microsoft.EntityFrameworkCore;

namespace Hadramout.Infrastructure;

public static class BackupProbe
{
    public static bool Verify() => Verify(null);

    public static bool Verify(Action<string>? progress)
    {
        var directory = Directory.CreateTempSubdirectory("hadramout-backup-probe-");
        try
        {
            progress?.Invoke("workspace-ready");
            string source = Path.Combine(directory.FullName, "source.db");
            string backup = Path.Combine(directory.FullName, "backup.db");
            string candidate = Path.Combine(directory.FullName, "candidate.db");
            using (var c = DatabaseStore.Open(source))
            using (var db = new NetworkDbContext(new DbContextOptionsBuilder<NetworkDbContext>().UseSqlite(c).Options))
            {
                progress?.Invoke("source-open");
                db.Sites.Add(new Site { Name = "backup-probe" });
                db.SaveChanges();
                progress?.Invoke("source-seeded");
                var receipt = DatabaseBackup.Create(source, backup);
                progress?.Invoke("snapshot-created");
                DatabaseBackup.PrepareRestore(backup, candidate, receipt.Sha256);
                progress?.Invoke("restore-prepared");
            }
            progress?.Invoke("source-closed");
            using var restored = DatabaseStore.Open(candidate);
            using var read = new NetworkDbContext(new DbContextOptionsBuilder<NetworkDbContext>().UseSqlite(restored).Options);
            progress?.Invoke("candidate-open");
            bool valid = read.Sites.Single().Name == "backup-probe"
                && AuditStore.ReadRecent(candidate).Count == 2;
            progress?.Invoke("candidate-checked");
            return valid;
        }
        finally
        {
            directory.Delete(recursive: true);
            progress?.Invoke("workspace-cleaned");
        }
    }
}
