using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using Hadramout.Core;
using Hadramout.Infrastructure;
namespace Hadramout.Desktop;
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // Diagnostic mode is dispatched before WPF initialization; non-shell probes
        // must not create a window or enter the application's normal data directory.
        if (args is ["--smoke-stage", var expected, var stage, var evidence])
            return RunSmokeStage(expected, stage, evidence);
        if (args is ["--smoke-test", var legacyExpected])
            return RuntimeCompatibility.MatchesArchitecture(legacyExpected, RuntimeInformation.ProcessArchitecture)
                && VerifyShell() && DatabaseProbe.Verify() && CredentialProbe.Verify() && BackupProbe.Verify()
                && EncryptedBackupProbe.Verify() && RestoreCredentialProbe.Verify()
                && DatabaseProbe.VerifyManagedStartup() ? 0 : 1;
        if (args.Length != 0) return 2;
        var app = new Application();
        // A normal launch holds the managed session for the full WPF lifetime.
        // Smoke tests above use isolated fixtures and never touch the user's database.
        ManagedDatabaseSession session;
        ManagedStartupStage startupStage = ManagedStartupStage.KnownFolder;
        try
        {
            session = ManagedDatabase.OpenApplicationSession(value => startupStage = value);
        }
        catch (Exception ex) when (ManagedStartupDiagnostic.IsExpected(ex))
        {
            MessageBox.Show(ManagedStartupDiagnostic.Describe(startupStage, ex),
                "حضرموت مايكروتيك", MessageBoxButton.OK, MessageBoxImage.Error);
            return 3;
        }
        using (session)
            return app.Run(new MainWindow(session));
    }

    private static bool VerifyShell()
    {
        var app = new Application();
        var window = new MainWindow();
        return window.FlowDirection == FlowDirection.RightToLeft && window.Content is not null
            && window.FindName("SavedRouterInput") is System.Windows.Controls.ComboBox
            && window.FindName("SaveButton") is System.Windows.Controls.Button { IsEnabled: false }
            && window.FindName("SavedPanel") is System.Windows.Controls.StackPanel { IsEnabled: false }
            && window.FindName("InventoryButton") is System.Windows.Controls.Button { IsEnabled: false }
            && window.FindName("ServiceButton") is System.Windows.Controls.Button { IsEnabled: false }
            && window.FindName("SecurityExpander") is System.Windows.Controls.Expander { IsExpanded: false }
            && window.FindName("SaveDetailsExpander") is System.Windows.Controls.Expander { IsExpanded: false }
            && window.FindName("SavedExpander") is System.Windows.Controls.Expander { IsExpanded: false }
            && window.FindName("ServiceExpander") is System.Windows.Controls.Expander { IsExpanded: false }
            && window.FindName("ActionFooter") is System.Windows.Controls.Border footer
            && System.Windows.Controls.Grid.GetRow(footer) == 2
            && window.FindName("ConnectionScroll") is System.Windows.Controls.ScrollViewer scroll
            && System.Windows.Controls.Grid.GetRow(scroll) == 1
            && window.FindName("PortInput") is System.Windows.Controls.TextBox { Text: "8728" }
            && window.FindName("UseTlsInput") is System.Windows.Controls.CheckBox { IsChecked: false }
            && window.FindName("SecurityExpander") is System.Windows.Controls.Expander { Visibility: Visibility.Collapsed }
            && window.FindName("SaveDetailsExpander") is System.Windows.Controls.Expander { Visibility: Visibility.Collapsed };
    }

    // Fixed allowlist, synthetic fixtures only. Record progress durably enough for
    // a killed test process to reveal which probe began. No credential values.
    private static int RunSmokeStage(string expected, string stage, string evidence)
    {
        var timer = Stopwatch.StartNew();
        void Progress(string checkpoint) => File.AppendAllText(evidence,
            $"CHECKPOINT {stage} {checkpoint} {timer.ElapsedMilliseconds}ms{Environment.NewLine}");
        Func<bool>? probe = stage switch
        {
            "shell" => VerifyShell,
            "database" => DatabaseProbe.Verify,
            "credential" => CredentialProbe.Verify,
            "backup" => () => BackupProbe.Verify(Progress),
            "encrypted-backup" => () => EncryptedBackupProbe.Verify(Progress),
            "restore-credential" => () => RestoreCredentialProbe.Verify(Progress),
            "managed-startup" => DatabaseProbe.VerifyManagedStartup,
            _ => null
        };
        if (probe is null || !Path.IsPathFullyQualified(evidence)) return 2;
        try
        {
            File.WriteAllText(evidence, $"START {stage} {RuntimeInformation.ProcessArchitecture}{Environment.NewLine}");
            if (!RuntimeCompatibility.MatchesArchitecture(expected, RuntimeInformation.ProcessArchitecture))
            {
                File.AppendAllText(evidence, $"FAIL {stage} architecture mismatch{Environment.NewLine}");
                return 1;
            }
            bool passed = probe();
            File.AppendAllText(evidence, $"{(passed ? "PASS" : "FAIL")} {stage} {timer.ElapsedMilliseconds}ms{Environment.NewLine}");
            return passed ? 0 : 1;
        }
        catch (Exception ex)
        {
            // Only type and HRESULT: do not accidentally include secrets or paths
            // from exception messages in an uploaded diagnostic.
            try
            {
                File.AppendAllText(evidence, $"ERROR {stage} {timer.ElapsedMilliseconds}ms {ex.GetType().FullName} 0x{ex.HResult:X8}{Environment.NewLine}");
            }
            catch (Exception logError) when (logError is IOException or UnauthorizedAccessException) { }
            return 1;
        }
    }
}
