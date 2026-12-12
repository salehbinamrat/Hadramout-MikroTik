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

        DesktopInstanceGate? instance;
        try { instance = DesktopInstanceGate.TryAcquire(); }
        catch (Exception ex) when (ManagedStartupDiagnostic.IsExpected(ex) ||
            ex is WaitHandleCannotBeOpenedException or System.ComponentModel.Win32Exception)
        {
            MessageBox.Show("تعذر التحقق من تشغيل نسخة واحدة من البرنامج بأمان. أغلق النسخ الأخرى وحاول مجدداً.",
                "حضرموت مايكروتيك", MessageBoxButton.OK, MessageBoxImage.Warning);
            return 3;
        }
        // A cooperating second process only signals the original one; it does
        // not open the database or create another WPF window.
        if (instance is null) return 0;
        using var instanceLease = instance;
        var app = new Application();
        // A normal launch holds the managed session for the full WPF lifetime.
        // Smoke tests above use isolated fixtures and never touch the user's database.
        ManagedDatabaseSession session;
        while (true)
        {
            ManagedStartupStage startupStage = ManagedStartupStage.KnownFolder;
            try
            {
                session = ManagedDatabase.OpenApplicationSession(value => startupStage = value);
                break;
            }
            catch (Exception ex) when (ManagedStartupDiagnostic.IsExpected(ex))
            {
                string report = ManagedStartupDiagnostic.Describe(startupStage, ex);
                if (ManagedStartupDiagnostic.IsSessionSharingViolation(startupStage, ex))
                {
                    if (MessageBox.Show(report + Environment.NewLine +
                        "بعد إغلاق النسخة الأخرى اضغط موافق لإعادة المحاولة، أو إلغاء للخروج.",
                        "حضرموت مايكروتيك", MessageBoxButton.OKCancel, MessageBoxImage.Warning,
                        MessageBoxResult.Cancel) == MessageBoxResult.OK)
                        continue;
                }
                else MessageBox.Show(report, "حضرموت مايكروتيك", MessageBoxButton.OK, MessageBoxImage.Error);
                return 3;
            }
        }
        using (session)
        {
            var window = new MainWindow(session);
            using var stop = new CancellationTokenSource();
            var listener = Task.Run(() =>
            {
                while (instance.WaitForActivation(stop.Token))
                {
                    // Queue, never synchronously invoke the UI from this worker.
                    _ = window.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (stop.IsCancellationRequested || !window.IsLoaded || !window.IsVisible)
                            return;
                        if (window.WindowState == WindowState.Minimized)
                            window.WindowState = WindowState.Normal;
                        // Windows may refuse foreground activation; no focus-stealing bypass.
                        window.Activate();
                    }));
                }
            });
            try { return app.Run(window); }
            finally
            {
                stop.Cancel();
                listener.GetAwaiter().GetResult();
            }
        }
    }

    private static bool VerifyShell()
    {
        var app = new Application();
        var window = new MainWindow();
        return window.FlowDirection == FlowDirection.RightToLeft && window.Content is not null
            && window.FindName("SavedRouterInput") is System.Windows.Controls.ComboBox
            && window.FindName("RememberLoginInput") is System.Windows.Controls.CheckBox { IsEnabled: false, IsChecked: false }
            && window.FindName("SavedLoginButton") is System.Windows.Controls.Button { IsEnabled: false }
            && window.FindName("LabConsent") is null && window.FindName("SaveDetailsExpander") is null
            && window.FindName("SavedPanel") is System.Windows.Controls.StackPanel { IsEnabled: false }
            && window.FindName("InventoryButton") is System.Windows.Controls.Button { IsEnabled: false }
            && window.FindName("ServiceButton") is System.Windows.Controls.Button { IsEnabled: false }
            && window.FindName("SecurityExpander") is System.Windows.Controls.Expander { IsExpanded: false }

            && window.FindName("SavedExpander") is System.Windows.Controls.Expander { IsExpanded: false }
            && window.FindName("ServiceExpander") is System.Windows.Controls.Expander { IsExpanded: false }
            && window.FindName("ActionFooter") is System.Windows.Controls.Border footer
            && System.Windows.Controls.Grid.GetRow(footer) == 2
            && window.FindName("ConnectionScroll") is System.Windows.Controls.ScrollViewer scroll
            && System.Windows.Controls.Grid.GetRow(scroll) == 1
            && window.FindName("PortInput") is System.Windows.Controls.TextBox { Text: "8728" }
            && window.FindName("UseTlsInput") is System.Windows.Controls.CheckBox { IsChecked: false }
            && window.FindName("SecurityExpander") is System.Windows.Controls.Expander { Visibility: Visibility.Collapsed }

            && window.FindName("OrdinarySavedList") is System.Windows.Controls.ComboBox { SelectedIndex: -1 } ordinary
            && window.FindName("SavedRouterInput") is System.Windows.Controls.ComboBox pinned
            && !ReferenceEquals(ordinary, pinned)
            && window.FindName("OrdinarySavedCheckButton") is System.Windows.Controls.Button { IsEnabled: false }
            && window.FindName("BuildIdentityText") is System.Windows.Controls.TextBlock identity
            && identity.Text == MainWindow.DescribeBuildIdentity()
            && identity.Text.Contains($" | {RuntimeInformation.ProcessArchitecture} | Windows ", StringComparison.Ordinal)
            && identity.Text.Contains(RuntimeInformation.FrameworkDescription, StringComparison.Ordinal)
            && identity.Text.Contains(" | Commit ", StringComparison.Ordinal)
            && MatchesExpectedBuildRevision(identity.Text)
            && VerifyGlossyTheme(window)
            && VerifyConnectionFormTransitions(window);
    }

    // Exercise loaded WPF resources and actual controls in the existing shell
    // smoke stage on each architecture and packaging type. No window/network.
    private static bool VerifyGlossyTheme(MainWindow window)
    {
        static bool Solid(object value, string hex) =>
            value is System.Windows.Media.SolidColorBrush brush &&
            brush.Color == (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);

        static bool Glossy(object value, string top, string bottom) =>
            value is System.Windows.Media.LinearGradientBrush gradient &&
            gradient.GradientStops.Count >= 3 &&
            gradient.GradientStops[0].Color == (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(top) &&
            gradient.GradientStops[gradient.GradientStops.Count - 1].Color ==
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(bottom);

        return Glossy(window.Background, "#103568", "#06162F")
            && Solid(window.FindResource("SurfaceBrush"), "#FFFFFF")
            && window.FindName("ThemeHeader") is System.Windows.Controls.Border header
            && Glossy(header.Background, "#245A9A", "#071F46")
            && window.FindName("HeaderTitle") is System.Windows.Controls.TextBlock title
            && Solid(title.Foreground, "#FFFFFF")
            && window.FindName("ConnectionScroll") is System.Windows.Controls.ScrollViewer scroll
            && Solid(scroll.Background, "#FFFFFF")
            && window.FindName("ActionFooter") is System.Windows.Controls.Border footer
            && Solid(footer.Background, "#FFFFFF")
            && window.FindName("HostInput") is System.Windows.Controls.TextBox host
            && Solid(host.Background, "#FFFFFF") && Solid(host.Foreground, "#10264A")
            && window.FindName("PasswordInput") is System.Windows.Controls.PasswordBox password
            && Solid(password.Background, "#FFFFFF") && Solid(password.Foreground, "#10264A")
            && window.FindName("CheckButton") is System.Windows.Controls.Button primary
            && Glossy(primary.Background, "#245A9A", "#071F46")
            && Solid(primary.Foreground, "#FFFFFF")
            && window.FindName("RefreshButton") is System.Windows.Controls.Button { IsEnabled: false } secondary
            && Solid(secondary.Background, "#E5EAF2") && Solid(secondary.Foreground, "#596C87")
            && Solid(window.FindResource("HoverSurfaceBrush"), "#EAF3FF")
            && window.FindName("SavedRouterInput") is System.Windows.Controls.ComboBox combo
            && Solid(combo.Background, "#FFFFFF")
            && window.FindName("SavedExpander") is System.Windows.Controls.Expander section
            && Solid(section.Background, "#FFFFFF");
    }

    // Packaging supplies the exact checked-out Git revision to every smoke process.
    // Standalone legacy smoke callers may omit it, but a supplied invalid or mismatched
    // value cannot be accepted, including an "unavailable" embedded revision.
    private static bool MatchesExpectedBuildRevision(string identity)
    {
        string? expected = Environment.GetEnvironmentVariable("HADRAMOUT_SMOKE_SOURCE_REVISION");
        if (expected is null) return true;
        return (expected.Length is 40 or 64) && expected.All(Uri.IsHexDigit)
            && identity.Contains($" | Commit {expected} | ", StringComparison.OrdinalIgnoreCase);
    }

    // Exercise the real WPF handlers without showing the window, connecting to a
    // router, or touching the normal database. The existing shell smoke is mandatory.
    private static bool VerifyConnectionFormTransitions(MainWindow window)
    {
        if (window.FindName("HostInput") is not System.Windows.Controls.TextBox host ||
            window.FindName("PortInput") is not System.Windows.Controls.TextBox port ||
            window.FindName("UsernameInput") is not System.Windows.Controls.TextBox user ||
            window.FindName("CertificateNameInput") is not System.Windows.Controls.TextBox name ||
            window.FindName("PinInput") is not System.Windows.Controls.TextBox pin ||
            window.FindName("CaPathInput") is not System.Windows.Controls.TextBox ca ||
            window.FindName("PasswordInput") is not System.Windows.Controls.PasswordBox password ||
            window.FindName("UseTlsInput") is not System.Windows.Controls.CheckBox tls ||
            window.FindName("PasswordEyeButton") is not System.Windows.Controls.Button eye ||
            window.FindName("RevealedPasswordInput") is not System.Windows.Controls.TextBox reveal ||
            window.FindName("SavedConsent") is not System.Windows.Controls.CheckBox savedConsent ||
            window.FindName("ServiceInput") is not System.Windows.Controls.ComboBox service ||
            window.FindName("ServiceButton") is not System.Windows.Controls.Button serviceButton ||
            window.FindName("CheckButton") is not System.Windows.Controls.Button checkButton ||
            window.FindName("SecurityExpander") is not System.Windows.Controls.Expander security ||
            window.FindName("RememberLoginInput") is not System.Windows.Controls.CheckBox remember ||
            window.FindName("ResultText") is not System.Windows.Controls.TextBlock result)
            return false;

        bool EditInvalidates(System.Windows.Controls.TextBox field, string value)
        {

            result.Text = "synthetic previous result";
            field.Text = value;
            return result.Text != "synthetic previous result";
        }
        void SwitchMode(bool enabled)
        {
            tls.IsChecked = enabled;
            tls.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        }

        if (!EditInvalidates(host, "127.0.0.1") ||
            !EditInvalidates(port, "8878") ||
            !EditInvalidates(user, "synthetic-user"))
            return false;
        // Editing a password after confirming must invalidate the previous evidence.

        result.Text = "synthetic previous result";
        password.Password = "synthetic";
        if (result.Text == "synthetic previous result")
            return false;
        eye.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (reveal.Visibility != Visibility.Visible || reveal.Text != "synthetic" || password.Visibility != Visibility.Collapsed) return false;
        eye.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (reveal.Visibility != Visibility.Collapsed || reveal.Text.Length != 0 || password.Password != "synthetic") return false;

        // A failed local validation clears the password but must retain the useful
        // validation message. Invalid port prevents any network access.
        port.Text = "0";

        checkButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (password.Password.Length != 0 || result.Text != "أدخل عنوان الراوتر واسم المستخدم ومنفذ الاتصال الصحيح.")
            return false;

        port.Text = "8728";
        password.Password = "synthetic";

        SwitchMode(true);
        if (port.Text != "8729" || password.Password.Length != 0 ||
            security.Visibility != Visibility.Visible ||
            remember.IsEnabled || security.IsExpanded)
            return false;

        if (!EditInvalidates(name, "synthetic-name") ||
            !EditInvalidates(pin, new string('A', 64)) ||
            !EditInvalidates(ca, "synthetic-ca.der"))
            return false;
        password.Password = "synthetic";

        SwitchMode(false);
        if (port.Text != "8728" || password.Password.Length != 0 ||
            security.Visibility != Visibility.Collapsed ||
            remember.IsEnabled)
            return false;

        // A non-default explicitly entered port must survive mode selection.
        port.Text = "8878";
        SwitchMode(true);
        SwitchMode(false);
        if (port.Text != "8878")
            return false;

        // Change the selected service on the real control without a database or
        // router. It must discard the old approval and result; no read is triggered.
        savedConsent.IsChecked = true;
        result.Text = "synthetic previous service result";
        service.SelectedIndex = 1;
        if (savedConsent.IsChecked != false || result.Text == "synthetic previous service result" ||
            serviceButton.IsEnabled)
            return false;

        if (window.FindName("LoginForm") is not System.Windows.Controls.StackPanel login ||
            window.FindName("ConnectedView") is not System.Windows.Controls.StackPanel summary ||
            window.FindName("ConnectedVersionText") is not System.Windows.Controls.TextBlock version ||
            window.FindName("ReturnLoginButton") is not System.Windows.Controls.Button back ||
            window.FindName("WorkspaceTabs") is not System.Windows.Controls.TabControl workspace ||
            window.FindName("WorkspaceOverviewTab") is not System.Windows.Controls.TabItem overview ||
            window.FindName("WorkspaceConnectionsTab") is not System.Windows.Controls.TabItem connections ||
            window.FindName("WorkspaceServicesTab") is not System.Windows.Controls.TabItem workspaceServices ||
            window.FindName("LocalInventoryButton") is not System.Windows.Controls.Button { IsEnabled: false } localRefresh ||
            window.FindName("LocalSitesCount") is not System.Windows.Controls.TextBlock sitesCount ||
            window.FindName("LocalRoutersCount") is not System.Windows.Controls.TextBlock routersCount ||
            window.FindName("LocalBackendsCount") is not System.Windows.Controls.TextBlock backendsCount ||
            window.FindName("LocalPlansCount") is not System.Windows.Controls.TextBlock plansCount ||
            window.FindName("LocalBatchesCount") is not System.Windows.Controls.TextBlock batchesCount ||
            window.FindName("LocalReservedCount") is not System.Windows.Controls.TextBlock reservedCount ||
            window.FindName("WorkspaceUm7Button") is not System.Windows.Controls.Button um7Shortcut ||
            window.FindName("ShellRoot") is not System.Windows.Controls.Grid shellRoot ||
            window.FindName("WorkspaceSavedButton") is not System.Windows.Controls.Button savedShortcut ||
            window.FindName("WorkspaceDiagnosticsTab") is not System.Windows.Controls.TabItem workspaceDiagnostics ||
            window.FindName("WorkspaceTransportText") is not System.Windows.Controls.TextBlock transport ||
            window.FindName("WorkspaceServiceButton") is not System.Windows.Controls.Button toolsShortcut ||
            window.FindName("ServiceExpander") is not System.Windows.Controls.Expander serviceExpander ||
            window.FindName("SavedExpander") is not System.Windows.Controls.Expander savedExpander ||
            window.FindName("VpnRouteInput") is not System.Windows.Controls.RadioButton vpn ||
            window.FindName("RouteHint") is not System.Windows.Controls.TextBlock hint ||
            window.FindName("DiagnosticsExpander") is not System.Windows.Controls.Expander diagnostics ||
            diagnostics.IsExpanded || summary.Visibility != Visibility.Collapsed ||
            !checkButton.IsDefault || !Equals(checkButton.Content, "اتصال"))
            return false;

        password.Password = "synthetic";

        vpn.IsChecked = true;
        if (password.Password.Length != 0 ||
            !hint.Text.Contains("VPN", StringComparison.Ordinal))
            return false;

        double loginWidth = window.Width, loginHeight = window.Height;
        window.ShowLoginResult("127.0.0.1", new RouterConnectionResult("unsupported", false));
        if (summary.Visibility != Visibility.Collapsed) return false;
        window.ShowLoginResult("127.0.0.1", new RouterConnectionResult("6.49.23 (stable)", true));
        if (login.Visibility != Visibility.Collapsed || summary.Visibility != Visibility.Visible ||
            checkButton.Visibility != Visibility.Collapsed ||
            version.Text != "RouterOS: 6.49.23 (stable)" || workspace.Items.Count != 16 ||
            workspace.TabStripPlacement != System.Windows.Controls.Dock.Right ||
            workspace.FlowDirection != FlowDirection.LeftToRight ||
            !double.IsPositiveInfinity(shellRoot.MaxWidth) ||
            !window.Title.Contains("لوحة العمل", StringComparison.Ordinal) ||
            !transport.Text.Contains("API العادي", StringComparison.Ordinal) ||
            !ReferenceEquals(workspace.SelectedItem, overview)) return false;
        if (localRefresh.IsEnabled || sitesCount.Text != "—" || reservedCount.Text != "—") return false;
        window.ShowLocalInventory(new LocalWorkspaceSnapshot(1, 2, 3, 4, 5, 0, DateTimeOffset.UtcNow));
        if (sitesCount.Text != "1" || routersCount.Text != "2" || backendsCount.Text != "3" ||
            plansCount.Text != "4" || batchesCount.Text != "5" || reservedCount.Text != "0") return false;
        // Dashboard buttons must select their real workspace page without
        // returning to login, clearing the last read, or starting a read.
        // Synthetic view evidence only; no network or managed database.
        var syntheticProfile = new SavedRouterProfile(Guid.NewGuid(), "synthetic-site", "synthetic-router", "127.0.0.1", 8729, true);
        foreach (var (kind, prefix) in new[] { (BackendKind.Hotspot, "Hotspot"),
            (BackendKind.UserManager6, "Um6"), (BackendKind.UserManager7, "Um7"), (BackendKind.Pppoe, "Pppoe") })
        {
            if (window.FindName(prefix + "ObservedCount") is not System.Windows.Controls.TextBlock observed ||
                window.FindName(prefix + "ObservedStatus") is not System.Windows.Controls.TextBlock observationStatus ||
                window.FindName(prefix + "ReadButton") is not System.Windows.Controls.Button { IsEnabled: false })
                return false;
            var family = kind == BackendKind.UserManager7 ? RouterOsFamily.V7 : RouterOsFamily.V6;
            window.ShowServiceObservation(new RouterOsServiceProbe(kind, family, RouterOsServiceProbeState.Readable, 0), syntheticProfile, DateTimeOffset.UtcNow);
            if (observed.Text != "0" || !observationStatus.Text.Contains("synthetic-router", StringComparison.Ordinal)) return false;
            window.ShowServiceObservation(new RouterOsServiceProbe(kind, family, RouterOsServiceProbeState.Rejected), syntheticProfile, DateTimeOffset.UtcNow);
            if (observed.Text != "—" || !observationStatus.Text.Contains("رفض", StringComparison.Ordinal)) return false;
        }
        if (window.FindName("RouterPackagesGrid") is not System.Windows.Controls.DataGrid
            { IsReadOnly: true, CanUserAddRows: false, CanUserDeleteRows: false } packagesGrid ||
            packagesGrid.Columns.Count != 4 ||
            window.FindName("RouterPackagesReadButton") is not System.Windows.Controls.Button { IsEnabled: false } ||
            window.FindName("RouterPackagesVersion") is not System.Windows.Controls.TextBlock packagesVersion ||
            window.FindName("RouterPackagesUmState") is not System.Windows.Controls.TextBlock packagesUm ||
            window.FindName("RouterPackagesStatus") is not System.Windows.Controls.TextBlock packagesStatus)
            return false;
        window.ShowPackagesObservation(new RouterOsInventory("6.49.23 (stable)", RouterOsFamily.V6,
            new RouterOsPackage[] { new("user-manager", "6.49.23", false, null), new("system", "6.49.23", null, "disable") },
            UserManagerPackageState.InstalledEnabled), syntheticProfile, DateTimeOffset.UtcNow);
        if (packagesGrid.Items.Count != 2 || !packagesUm.Text.Contains("مفعلة", StringComparison.Ordinal) ||
            !packagesStatus.Text.Contains("synthetic-router", StringComparison.Ordinal)) return false;
        window.ShowPackagesObservation(new RouterOsInventory("7.1", RouterOsFamily.V7, Array.Empty<RouterOsPackage>(),
            UserManagerPackageState.NotListed), syntheticProfile, DateTimeOffset.UtcNow);
        if (packagesGrid.Items.Count != 0 || !packagesStatus.Text.Contains("0", StringComparison.Ordinal) ||
            !packagesUm.Text.Contains("لم تظهر", StringComparison.Ordinal)) return false;
        window.ShowPackagesObservation(new RouterOsInventory("5.0", RouterOsFamily.Unsupported,
            Array.Empty<RouterOsPackage>(), UserManagerPackageState.Unknown), syntheticProfile, DateTimeOffset.UtcNow);
        if (packagesGrid.ItemsSource is not null || !packagesStatus.Text.Contains("غير مدعومة", StringComparison.Ordinal) ||
            packagesUm.Text != "User Manager: غير مقروء") return false;
        if (window.FindName("ResourceReadButton") is not System.Windows.Controls.Button { IsEnabled: false } ||
            window.FindName("ResourceCpuBar") is not System.Windows.Controls.ProgressBar cpuBar ||
            window.FindName("ResourceMemoryBar") is not System.Windows.Controls.ProgressBar memoryBar ||
            window.FindName("ResourceCpuText") is not System.Windows.Controls.TextBlock cpuText ||
            window.FindName("ResourceMemoryText") is not System.Windows.Controls.TextBlock memoryText ||
            window.FindName("ResourceStatusText") is not System.Windows.Controls.TextBlock resourceStatus)
            return false;
        window.ShowResourceObservation(new RouterOsResourceObservation("6.49.23 (stable)", RouterOsFamily.V6,
            0, 1048576, 1048576, "1d02:03:04"), syntheticProfile, DateTimeOffset.UtcNow);
        if (cpuBar.Visibility != Visibility.Visible || memoryBar.Visibility != Visibility.Visible ||
            cpuBar.Value != 0 || memoryBar.Value != 0 || !cpuText.Text.Contains("0%", StringComparison.Ordinal) ||
            !resourceStatus.Text.Contains("synthetic-router", StringComparison.Ordinal)) return false;
        window.ShowResourceObservation(new RouterOsResourceObservation("7.20.1", RouterOsFamily.V7,
            75, 2097152, 1048576, "1h"), syntheticProfile, DateTimeOffset.UtcNow);
        if (cpuBar.Value != 75 || memoryBar.Value != 50 || !memoryText.Text.Contains("50%", StringComparison.Ordinal)) return false;
        window.ShowResourceObservation(new RouterOsResourceObservation("5.0", RouterOsFamily.Unsupported,
            null, null, null, null), syntheticProfile, DateTimeOffset.UtcNow);
        if (cpuBar.Visibility != Visibility.Collapsed || memoryBar.Visibility != Visibility.Collapsed ||
            !resourceStatus.Text.Contains("غير متاحة", StringComparison.Ordinal)) return false;
        if (window.FindName("HotspotSessionCountText") is not System.Windows.Controls.TextBlock hotspotSessions ||
            window.FindName("PppoeSessionCountText") is not System.Windows.Controls.TextBlock pppoeSessions ||
            window.FindName("HotspotSessionReadButton") is not System.Windows.Controls.Button { IsEnabled: false } ||
            window.FindName("PppoeSessionReadButton") is not System.Windows.Controls.Button { IsEnabled: false } ||
            window.FindName("HotspotSessionStatus") is not System.Windows.Controls.TextBlock sessionStatus)
            return false;
        window.ShowSessionCount(new RouterOsSessionCount(BackendKind.Hotspot, RouterOsFamily.V6, RouterOsServiceProbeState.Readable, 0), syntheticProfile, DateTimeOffset.UtcNow);
        window.ShowSessionCount(new RouterOsSessionCount(BackendKind.Pppoe, RouterOsFamily.V7, RouterOsServiceProbeState.Readable, 15), syntheticProfile, DateTimeOffset.UtcNow);
        if (hotspotSessions.Text != "Hotspot: 0" || pppoeSessions.Text != "PPPoE: 15" ||
            !sessionStatus.Text.Contains("synthetic-router", StringComparison.Ordinal)) return false;
        window.ShowSessionCount(new RouterOsSessionCount(BackendKind.Hotspot, RouterOsFamily.V6, RouterOsServiceProbeState.Rejected), syntheticProfile, DateTimeOffset.UtcNow);
        if (hotspotSessions.Text != "Hotspot: —" || pppoeSessions.Text != "PPPoE: 15") return false;
        window.ResetServiceObservations();
        if (hotspotSessions.Text != "Hotspot: —" || pppoeSessions.Text != "PPPoE: —") return false;
        if (cpuText.Text != "المعالج: غير مقاس" || memoryBar.Visibility != Visibility.Collapsed) return false;
        if (packagesGrid.ItemsSource is not null || packagesVersion.Text != "إصدار الحزم: غير مقروء" ||
            packagesStatus.Text != "لم تُقرأ الحزم بعد.") return false;
        if (window.FindName("HotspotObservedCount") is not System.Windows.Controls.TextBlock { Text: "—" } ||
            window.FindName("Um7ObservedStatus") is not System.Windows.Controls.TextBlock { Text: "لم تُقرأ الخدمة بعد." }) return false;
        var lastVersion = version.Text;
        var lastTransport = transport.Text;
        var lastResult = result.Text;
        foreach (var (buttonName, tabName) in new[]
        {
            ("DashboardConnectionsButton", "WorkspaceConnectionsTab"),
            ("DashboardPlansButton", "ModulePlans"),
            ("DashboardDiagnosticsButton", "WorkspaceDiagnosticsTab"),
            ("DashboardCardsButton", "ModuleCards"),
            ("DashboardSessionsButton", "ModuleSessions"),
            ("DashboardMonitoringButton", "ModuleMonitoring"),
            ("ServiceModuleHotspotButton", "ModuleHotspot"),
            ("ServiceModuleUm6Button", "ModuleUm6"),
            ("ServiceModuleUm7Button", "ModuleUm7"),
            ("ServiceModulePppoeButton", "ModulePppoe")
        })
        {
            workspace.SelectedItem = buttonName.StartsWith("ServiceModule", StringComparison.Ordinal) ? workspaceServices : overview;
            if (window.FindName(buttonName) is not System.Windows.Controls.Button shortcut ||
                window.FindName(tabName) is not System.Windows.Controls.TabItem destination)
                return false;
            shortcut.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            if (!ReferenceEquals(workspace.SelectedItem, destination) ||
                login.Visibility != Visibility.Collapsed || summary.Visibility != Visibility.Visible ||
                checkButton.Visibility != Visibility.Collapsed || version.Text != lastVersion ||
                transport.Text != lastTransport || result.Text != lastResult ||
                sitesCount.Text != "1" || reservedCount.Text != "0" || serviceButton.IsEnabled ||
                !window.Title.Contains("لوحة العمل", StringComparison.Ordinal))
                return false;
        }
        foreach (string pageName in new[] { "ModuleHotspot", "ModuleUm6", "ModuleUm7", "ModulePppoe", "ModulePlans", "ModuleCards", "ModuleSessions", "ModulePrint", "ModuleSales", "ModuleReports", "ModuleMonitoring", "ModuleSettings" })
        {
            if (window.FindName(pageName) is not System.Windows.Controls.TabItem page) return false;
            workspace.SelectedItem = page;
            if (!ReferenceEquals(workspace.SelectedItem, page)) return false;
        }
        if (window.FindName("WorkspaceRefreshProfilesButton") is not System.Windows.Controls.Button { IsEnabled: false } ||
            window.FindName("WorkspaceTlsProfilesGrid") is not System.Windows.Controls.DataGrid { IsReadOnly: true, CanUserAddRows: false, CanUserDeleteRows: false } tlsGrid ||
            window.FindName("WorkspaceOrdinaryProfilesGrid") is not System.Windows.Controls.DataGrid { IsReadOnly: true, CanUserAddRows: false, CanUserDeleteRows: false } ordinaryGrid ||
            ReferenceEquals(tlsGrid, ordinaryGrid) || tlsGrid.Columns.Count != 5 || ordinaryGrid.Columns.Count != 5 ||
            window.FindName("WorkspaceProfilesRefreshStatus") is not System.Windows.Controls.TextBlock { Text: "لم تُقرأ قائمة الاتصالات بعد." })
            return false;
        if (window.FindName("ModulePrint") is not System.Windows.Controls.TabItem printTab ||
            window.FindName("PreviewPaperInput") is not System.Windows.Controls.ComboBox { SelectedIndex: 0 } paper ||
            window.FindName("PreviewLandscapeInput") is not System.Windows.Controls.CheckBox orientation ||
            window.FindName("PreviewCardWidthInput") is not System.Windows.Controls.TextBox cardWidth ||
            window.FindName("PreviewNameRightInput") is not System.Windows.Controls.TextBox nameRight ||
            window.FindName("PreviewNameTopInput") is not System.Windows.Controls.TextBox nameTop ||
            window.FindName("PreviewPasswordRightInput") is not System.Windows.Controls.TextBox passwordRight ||
            window.FindName("PreviewPasswordTopInput") is not System.Windows.Controls.TextBox passwordTop ||
            window.FindName("PreviewPaperButton") is not System.Windows.Controls.Button preview ||
            window.FindName("ResetPaperPreviewButton") is not System.Windows.Controls.Button resetPreview ||
            window.FindName("PaperPreviewCanvas") is not System.Windows.Controls.Canvas canvas ||
            window.FindName("PaperPreviewStatus") is not System.Windows.Controls.TextBlock paperStatus ||
            window.FindName("ActualPrintButton") is not System.Windows.Controls.Button { IsEnabled: false } ||
            window.FindName("PrintPdfButton") is not System.Windows.Controls.Button { IsEnabled: false })
            return false;
        if (window.FindName("PrintReferenceGrid") is not System.Windows.Controls.Grid printGrid ||
            printGrid.FlowDirection != System.Windows.FlowDirection.RightToLeft ||
            window.FindName("PrintToolsPanel") is not System.Windows.Controls.StackPanel toolsPanel ||
            window.FindName("PrintPreviewPanel") is not System.Windows.Controls.StackPanel previewPanel ||
            window.FindName("PreviewColumnsMetric") is not System.Windows.Controls.TextBlock columnsMetric ||
            window.FindName("PreviewRowsMetric") is not System.Windows.Controls.TextBlock rowsMetric ||
            window.FindName("PreviewCapacityMetric") is not System.Windows.Controls.TextBlock capacityMetric ||
            window.FindName("PreviewPaperSizeMetric") is not System.Windows.Controls.TextBlock sizeMetric) return false;
        window.ArrangePrintReference(900);
        if (System.Windows.Controls.Grid.GetColumn(toolsPanel) != 0 ||
            System.Windows.Controls.Grid.GetColumn(previewPanel) != 1 ||
            System.Windows.Controls.Grid.GetRow(previewPanel) != 0 ||
            !printGrid.ColumnDefinitions[1].Width.IsStar) return false;
        window.ArrangePrintReference(700);
        if (System.Windows.Controls.Grid.GetColumn(previewPanel) != 0 ||
            System.Windows.Controls.Grid.GetRow(previewPanel) != 1 ||
            printGrid.ColumnDefinitions[1].Width.Value != 0 ||
            capacityMetric.Text != "—") return false;
        if (window.FindName("SavePreviewPresetButton") is not System.Windows.Controls.Button { IsEnabled: false } ||
            window.FindName("LoadPreviewPresetButton") is not System.Windows.Controls.Button { IsEnabled: false } ||
            window.FindName("PreviewPresetStatus") is not System.Windows.Controls.TextBlock) return false;
        if (window.FindName("PreviewTemplateSlotInput") is not System.Windows.Controls.ComboBox { SelectedIndex: 0 } slots ||
            slots.Items.Count != 9 ||
            window.FindName("PreviewTemplateLabelInput") is not System.Windows.Controls.TextBox { IsEnabled: false } labelInput ||
            window.FindName("SavePreviewTemplateLabelButton") is not System.Windows.Controls.Button { IsEnabled: false } ||
            window.FindName("ReadPreviewTemplateLabelsButton") is not System.Windows.Controls.Button { IsEnabled: false })
            return false;
        var labels = Enumerable.Repeat(new VoucherTemplateLabelResult(VoucherTemplateLabelState.Missing, null), 9).ToArray();
        labels[0] = new(VoucherTemplateLabelState.Loaded, "يومي");
        labels[2] = new(VoucherTemplateLabelState.Loaded, "يومي");
        labels[3] = new(VoucherTemplateLabelState.Invalid, null);
        window.ApplyPreviewTemplateLabels(labels);
        if (slots.SelectedIndex != 0 || labelInput.Text != "يومي" ||
            slots.Items[0] is not System.Windows.Controls.ComboBoxItem { Content: "القالب الافتراضي — يومي" } ||
            slots.Items[2] is not System.Windows.Controls.ComboBoxItem { Content: "قالب 2 — يومي" } ||
            slots.Items[3] is not System.Windows.Controls.ComboBoxItem { Content: "قالب 3" }) return false;
        slots.SelectedIndex = 2;
        if (labelInput.Text != "يومي" || canvas.Children.Count != 0) return false;
        slots.SelectedIndex = 3;
        if (labelInput.Text != "") return false;
        slots.SelectedIndex = 0;
        if (window.FindName("PlanPreviewSlotInput") is not System.Windows.Controls.ComboBox { IsEnabled: false } planSlots ||
            planSlots.Items.Count != 9 ||
            planSlots.Items[2] is not System.Windows.Controls.ComboBoxItem { Content: "قالب 2 — يومي" } ||
            window.FindName("AssignPlanPreviewButton") is not System.Windows.Controls.Button { IsEnabled: false } ||
            window.FindName("OpenPlanPreviewButton") is not System.Windows.Controls.Button { IsEnabled: false } ||
            window.FindName("UnassignPlanPreviewButton") is not System.Windows.Controls.Button { IsEnabled: false }) return false;
        var syntheticPreset = new VoucherPreviewTemplate(PreviewPaperKind.A5, true, 48m, 30m, 3m, 3m);
        if (window.ApplyPlanPreview(new(PlanPreviewTemplateState.Unassigned, null, null)) ||
            slots.SelectedIndex != 0 ||
            !window.ApplyPlanPreview(new(PlanPreviewTemplateState.Loaded, 2,
                new(VoucherPreviewTemplateLoadState.Loaded, syntheticPreset, null))) ||
            slots.SelectedIndex != 2 || planSlots.SelectedIndex != 2 || workspace.SelectedItem != printTab ||
            window.ApplyPlanPreview(new(PlanPreviewTemplateState.InvalidTemplate, 3, null)) ||
            slots.SelectedIndex != 2) return false;
        slots.SelectedIndex = 0;
        window.ApplyPreviewTemplate(syntheticPreset);
        if (!window.TryReadPreviewTemplate(out var roundTrip) || roundTrip != syntheticPreset ||
            canvas.Children.Count != 0 || paper.SelectedIndex != 1 || orientation.IsChecked != true) return false;
        cardWidth.Text = "0";
        if (window.TryReadPreviewTemplate(out _)) return false;
        resetPreview.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        workspace.SelectedItem = printTab;
        preview.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (canvas.Children.Count != 32 || canvas.Width != 630 || canvas.Height != 891 ||
            !paperStatus.Text.Contains("32", StringComparison.Ordinal)) return false;
        if (canvas.Children[0] is not System.Windows.Controls.Border
            { Child: System.Windows.Controls.Canvas { ClipToBounds: true } sample } ||
            sample.Children.Count != 2 ||
            sample.Children[0] is not System.Windows.Controls.TextBlock { Text: "مستخدم", Width: 90, Height: 22.5 } nameField ||
            sample.Children[1] is not System.Windows.Controls.TextBlock { Text: "مرور" } passwordField ||
            System.Windows.Controls.Canvas.GetLeft(nameField) != 36 ||
            System.Windows.Controls.Canvas.GetTop(nameField) != 11.25 ||
            System.Windows.Controls.Canvas.GetTop(passwordField) != 45 ||
            canvas.Children[1] is not System.Windows.Controls.Border
            { Child: System.Windows.Controls.TextBlock { Text: "نموذج" } }) return false;
        if (window.FindName("PreviewSampleCountInput") is not System.Windows.Controls.TextBox sampleCountInput ||
            window.FindName("PreviewPageNumberInput") is not System.Windows.Controls.TextBox pageNumberInput ||
            window.FindName("PreviewPreviousPageButton") is not System.Windows.Controls.Button previousPage ||
            window.FindName("PreviewNextPageButton") is not System.Windows.Controls.Button nextPage ||
            window.FindName("PreviewPageRangeStatus") is not System.Windows.Controls.TextBlock rangeStatus ||
            previousPage.IsEnabled || nextPage.IsEnabled) return false;
        sampleCountInput.Text = "33";
        if (canvas.Children.Count != 0 || rangeStatus.Text != "—" || nextPage.IsEnabled) return false;
        preview.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (canvas.Children.Count != 32 || previousPage.IsEnabled || !nextPage.IsEnabled ||
            !rangeStatus.Text.Contains("صفحة 1 من 2", StringComparison.Ordinal)) return false;
        nextPage.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (pageNumberInput.Text != "2" || canvas.Children.Count != 1 || !previousPage.IsEnabled || nextPage.IsEnabled ||
            !rangeStatus.Text.Contains("33–33", StringComparison.Ordinal) ||
            System.Windows.Controls.Canvas.GetLeft((UIElement)canvas.Children[0]) != 477) return false;
        previousPage.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (pageNumberInput.Text != "1" || canvas.Children.Count != 32) return false;
        pageNumberInput.Text = "3";
        preview.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (canvas.Children.Count != 0 || previousPage.IsEnabled || nextPage.IsEnabled || rangeStatus.Text != "—") return false;
        pageNumberInput.Text = "1"; sampleCountInput.Text = "10001";
        preview.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (canvas.Children.Count != 0 || rangeStatus.Text != "—") return false;
        sampleCountInput.Text = "";
        preview.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (canvas.Children.Count != 32 || nextPage.IsEnabled) return false;
        if (window.FindName("PreviewPaletteInput") is not System.Windows.Controls.ComboBox palette ||
            window.FindName("PreviewFontSizeInput") is not System.Windows.Controls.ComboBox fontSize ||
            window.FindName("PreviewBoldInput") is not System.Windows.Controls.CheckBox bold) return false;
        palette.SelectedIndex = 1;
        fontSize.SelectedIndex = 2;
        bold.IsChecked = true;
        if (canvas.Children.Count != 0) return false;
        preview.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (canvas.Children.Count != 32 ||
            canvas.Children[0] is not System.Windows.Controls.Border { Child: System.Windows.Controls.Canvas styled } styledCard ||
            styledCard.Background != System.Windows.Media.Brushes.Navy ||
            styled.Children.Count != 2 ||
            styled.Children[0] is not System.Windows.Controls.TextBlock styledField ||
            styledField.Foreground != System.Windows.Media.Brushes.White || styledField.FontSize != 12 ||
            styledField.FontWeight != FontWeights.Bold) return false;
        nameRight.Text = "9";
        nameTop.Text = "6";
        passwordRight.Text = "10";
        passwordTop.Text = "17";
        if (canvas.Children.Count != 0) return false;
        preview.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (canvas.Children.Count != 32 ||
            canvas.Children[0] is not System.Windows.Controls.Border { Child: System.Windows.Controls.Canvas moved } ||
            moved.Children.Count != 2 ||
            System.Windows.Controls.Canvas.GetLeft(moved.Children[0]) != 27 ||
            System.Windows.Controls.Canvas.GetTop(moved.Children[0]) != 18 ||
            System.Windows.Controls.Canvas.GetLeft(moved.Children[1]) != 24 ||
            System.Windows.Controls.Canvas.GetTop(moved.Children[1]) != 51) return false;
        if (!window.TryReadDesignTemplate(out var fullPreset) ||
            fullPreset?.Design != new VoucherPreviewDesign(9m, 6m, 10m, 17m, 1, 12, true))
            return false;
        window.ApplyPreviewTemplate(syntheticPreset);
        window.ApplyPreviewTemplate(fullPreset!);
        if (!window.TryReadDesignTemplate(out var restoredDesign) || restoredDesign != fullPreset ||
            palette.SelectedIndex != 1 || fontSize.SelectedIndex != 2 || bold.IsChecked != true ||
            canvas.Children.Count != 0) return false;
        if (window.FindName("PreviewNameWidthInput") is not System.Windows.Controls.TextBox nameWidth ||
            window.FindName("PreviewNameHeightInput") is not System.Windows.Controls.TextBox nameHeight ||
            window.FindName("PreviewPasswordWidthInput") is not System.Windows.Controls.TextBox passwordWidth ||
            window.FindName("PreviewPasswordHeightInput") is not System.Windows.Controls.TextBox passwordHeight) return false;
        nameWidth.Text = "24"; nameHeight.Text = "6";
        passwordWidth.Text = "20"; passwordHeight.Text = "5";
        if (!window.TryReadDesignTemplate(out var sizedPreset) || sizedPreset?.Design is not { NameWidth: 24m, NameHeight: 6m, PasswordWidth: 20m, PasswordHeight: 5m } ||
            !window.NudgePreviewField(false, 1, 0) || nameRight.Text != "8" ||
            !window.NudgePreviewField(true, 0, -1) || passwordTop.Text != "16" ||
            !window.TryReadDesignTemplate(out var nudgedPreset) || nudgedPreset is null) return false;
        preview.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (columnsMetric.Text != "4" || rowsMetric.Text != "8" || capacityMetric.Text != "32" ||
            sizeMetric.Text != "210 × 297 mm") return false;
        if (canvas.Children.Count != 32 ||
            canvas.Children[0] is not System.Windows.Controls.Border { Child: System.Windows.Controls.Canvas sizedCanvas } ||
            sizedCanvas.Children[0] is not System.Windows.Controls.TextBlock { Width: 72, Height: 18 } sizedField ||
            System.Windows.Controls.Canvas.GetLeft(sizedField) != 48 ||
            sizedCanvas.Children[1] is not System.Windows.Controls.TextBlock { Width: 60, Height: 15 } sizedPassword ||
            System.Windows.Controls.Canvas.GetTop(sizedPassword) != 48) return false;
        if (window.FindName("CardDetailHost") is not System.Windows.Controls.Border { Width: 288, Height: 180, Child: System.Windows.Controls.Canvas enlarged } detail ||
            enlarged.Children.Count != 2 ||
            enlarged.Children[0] is not System.Windows.Controls.TextBlock { Width: 144, Height: 36, FontSize: 24 } enlargedName ||
            System.Windows.Controls.Canvas.GetLeft(enlargedName) != 96 ||
            !window.MovePreviewField(false, 1000m, -1000m) || nameRight.Text != "0" || nameTop.Text != "0" ||
            passwordTop.Text != "16" || detail.Child is not null) return false;
        window.ApplyPreviewTemplate(nudgedPreset);
        nameWidth.Text = "49";
        if (columnsMetric.Text != "—" || rowsMetric.Text != "—" || capacityMetric.Text != "—" || sizeMetric.Text != "—") return false;
        if (window.MovePreviewField(false, 0, 0) || window.NudgePreviewField(false, 1, 0) || window.TryReadDesignTemplate(out _)) return false;
        window.ApplyPreviewTemplate(nudgedPreset);
        if (!window.TryReadDesignTemplate(out var restoredSized) || restoredSized != nudgedPreset) return false;
        if (window.FindName("PreviewLoginModeInput") is not System.Windows.Controls.ComboBox { SelectedIndex: 2 } previewMode ||
            window.FindName("CardDetailStatus") is not System.Windows.Controls.TextBlock detailStatus) return false;
        if (!window.MovePreviewField(true, 16m, 6m)) return false;
        preview.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (!detailStatus.Text.Contains("يتداخل", StringComparison.Ordinal)) return false;
        previewMode.SelectedIndex = 0;
        preview.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (detailStatus.Text.Contains("يتداخل", StringComparison.Ordinal) ||
            detail.Child is not System.Windows.Controls.Canvas oneFieldDetail ||
            oneFieldDetail.Children.Count != 1) return false;
        window.ApplyPreviewTemplate(nudgedPreset);
        previewMode.SelectedIndex = 0;
        preview.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (canvas.Children.Count != 32 ||
            canvas.Children[0] is not System.Windows.Controls.Border { Child: System.Windows.Controls.Canvas singleSample } ||
            singleSample.Children.Count != 1 ||
            singleSample.Children[0] is not System.Windows.Controls.TextBlock { Text: "مستخدم", Width: 72 }) return false;
        previewMode.SelectedIndex = 1;
        if (canvas.Children.Count != 0) return false;
        preview.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (canvas.Children[0] is not System.Windows.Controls.Border { Child: System.Windows.Controls.Canvas sharedSample } ||
            sharedSample.Children.Count != 1 ||
            sharedSample.Children[0] is not System.Windows.Controls.TextBlock { Text: "رمز موحّد" }) return false;
        if (!window.TryReadDesignTemplate(out var modeIndependent) || modeIndependent != nudgedPreset) return false;
        previewMode.SelectedIndex = 2;
        window.ResetSelectedPreviewField(false);
        if (nameWidth.Text != "" || nameHeight.Text != "" || nameRight.Text != "" || nameTop.Text != "" ||
            passwordWidth.Text != "20" || passwordHeight.Text != "5" || passwordTop.Text != "16" ||
            palette.SelectedIndex != 1 || canvas.Children.Count != 0) return false;
        window.ApplyPreviewTemplate(fullPreset!);
        if (nameWidth.Text != "" || nameHeight.Text != "" || passwordWidth.Text != "" || passwordHeight.Text != "") return false;
        if (window.FindName("PreviewQrEnabledInput") is not System.Windows.Controls.CheckBox qrEnabled ||
            window.FindName("PreviewQrGeometryPanel") is not System.Windows.Controls.Primitives.UniformGrid qrPanel ||
            window.FindName("PreviewQrRightInput") is not System.Windows.Controls.TextBox qrRight ||
            window.FindName("PreviewQrTopInput") is not System.Windows.Controls.TextBox qrTop ||
            window.FindName("PreviewQrSizeInput") is not System.Windows.Controls.TextBox qrSize ||
            qrEnabled.IsChecked != false || qrPanel.IsEnabled) return false;
        qrEnabled.IsChecked = true;
        qrRight.Text = "1"; qrTop.Text = "1"; qrSize.Text = "8";
        if (!window.TryReadDesignTemplate(out var qrPreset) || qrPreset?.Design?.QrArea != new VoucherPreviewQrArea(1, 1, 8)) return false;
        preview.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (canvas.Children.Count != 32 ||
            canvas.Children[0] is not System.Windows.Controls.Border { Child: System.Windows.Controls.Canvas qrSample } ||
            qrSample.Children.Count != 3 ||
            qrSample.Children[2] is not System.Windows.Controls.Border { Width: 24, Height: 24, Child: System.Windows.Controls.TextBlock { Text: "QR" } } qrMarker ||
            System.Windows.Controls.Canvas.GetLeft(qrMarker) != 117 || System.Windows.Controls.Canvas.GetTop(qrMarker) != 3) return false;
        qrRight.Text = "10"; qrTop.Text = "18";
        preview.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (!detailStatus.Text.Contains("تتداخل مساحة QR", StringComparison.Ordinal)) return false;
        previewMode.SelectedIndex = 0;
        preview.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (detailStatus.Text.Contains("تتداخل مساحة QR", StringComparison.Ordinal) ||
            detail.Child is not System.Windows.Controls.Canvas qrSingle ||
            qrSingle.Children.Count != 2) return false;
        previewMode.SelectedIndex = 2;
        qrSize.Text = "300";
        if (window.TryReadDesignTemplate(out _) || canvas.Children.Count != 0) return false;
        qrEnabled.IsChecked = false;
        if (!window.TryReadDesignTemplate(out var disabledQr) || disabledQr?.Design?.QrArea is not null) return false;
        window.ApplyPreviewTemplate(qrPreset!);
        if (qrSize.Text != "8" || qrEnabled.IsChecked != true ||
            !window.TryReadDesignTemplate(out var qrRestored) || qrRestored != qrPreset) return false;
        window.ApplyPreviewTemplate(fullPreset!);
        if (qrEnabled.IsChecked != false || qrPanel.IsEnabled) return false;
        if (window.FindName("PreviewNameFontInput") is not System.Windows.Controls.ComboBox nameFont ||
            window.FindName("PreviewNameWeightInput") is not System.Windows.Controls.ComboBox nameWeight ||
            window.FindName("PreviewNameAlignInput") is not System.Windows.Controls.ComboBox nameAlign ||
            window.FindName("PreviewPasswordFontInput") is not System.Windows.Controls.ComboBox passwordFont ||
            window.FindName("PreviewPasswordWeightInput") is not System.Windows.Controls.ComboBox passwordWeight ||
            window.FindName("PreviewPasswordAlignInput") is not System.Windows.Controls.ComboBox passwordAlign ||
            window.FindName("ResetNameAppearanceButton") is not System.Windows.Controls.Button resetNameAppearance ||
            window.FindName("ResetPasswordAppearanceButton") is not System.Windows.Controls.Button resetPasswordAppearance ||
            window.FindName("ResetFieldAppearanceButton") is not System.Windows.Controls.Button resetAppearance) return false;
        nameFont.SelectedIndex = 5; nameWeight.SelectedIndex = 1; nameAlign.SelectedIndex = 2;
        passwordFont.SelectedIndex = 1; passwordWeight.SelectedIndex = 2; passwordAlign.SelectedIndex = 3;
        if (!window.TryReadDesignTemplate(out var fieldAppearancePreset) || fieldAppearancePreset?.Design is not { } fieldAppearance ||
            fieldAppearance.NameAppearance != new VoucherFieldAppearance(16, false, 1) ||
            fieldAppearance.PasswordAppearance != new VoucherFieldAppearance(8, true, 2)) return false;
        preview.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (canvas.Children[0] is not System.Windows.Controls.Border { Child: System.Windows.Controls.Canvas appearanceSample } ||
            appearanceSample.Children[0] is not System.Windows.Controls.TextBlock { FontSize: 16, TextAlignment: TextAlignment.Center } nameAppearanceField ||
            nameAppearanceField.FontWeight != FontWeights.Normal ||
            appearanceSample.Children[1] is not System.Windows.Controls.TextBlock { FontSize: 8, TextAlignment: TextAlignment.Right } passwordAppearanceField ||
            passwordAppearanceField.FontWeight != FontWeights.Bold ||
            detail.Child is not System.Windows.Controls.Canvas appearanceDetail ||
            appearanceDetail.Children[0] is not System.Windows.Controls.TextBlock { FontSize: 32 } ||
            appearanceDetail.Children[1] is not System.Windows.Controls.TextBlock { FontSize: 16 }) return false;
        window.ApplyPreviewTemplate(fullPreset!);
        if (nameFont.SelectedIndex != 0 || passwordWeight.SelectedIndex != 0) return false;
        window.ApplyPreviewTemplate(fieldAppearancePreset!);
        if (nameFont.SelectedIndex != 5 || nameAlign.SelectedIndex != 2 || passwordFont.SelectedIndex != 1 ||
            !window.TryReadDesignTemplate(out var restoredAppearance) || restoredAppearance != fieldAppearancePreset) return false;
        resetNameAppearance.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (!window.TryReadDesignTemplate(out var nameReset) ||
            nameReset?.Design is not { NameAppearance: null, PasswordAppearance: not null } ||
            nameReset.Design.PasswordAppearance != fieldAppearance.PasswordAppearance ||
            canvas.Children.Count != 0) return false;
        window.ApplyPreviewTemplate(fieldAppearancePreset!);
        resetPasswordAppearance.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (!window.TryReadDesignTemplate(out var passwordReset) ||
            passwordReset?.Design is not { NameAppearance: not null, PasswordAppearance: null } ||
            passwordReset.Design.NameAppearance != fieldAppearance.NameAppearance) return false;
        window.ApplyPreviewTemplate(fieldAppearancePreset!);
        resetAppearance.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (canvas.Children.Count != 0 || !window.TryReadDesignTemplate(out var inheritedAppearance) ||
            inheritedAppearance != fullPreset) return false;
        // Synthetic PNG, no file dialog or account data. Disk-read smoke uses an isolated temp directory.
        var source = System.Windows.Media.Imaging.BitmapSource.Create(2, 1, 96, 96,
            System.Windows.Media.PixelFormats.Bgra32, null, new byte[] { 0, 0, 255, 255, 255, 0, 0, 255 }, 8);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(source));
        using var png = new MemoryStream();
        encoder.Save(png);
        var artwork = PreviewArtwork.Decode(png.ToArray());
        var artworkTemp = Directory.CreateTempSubdirectory("hadramout-artwork-");
        try
        {
            string artworkPath = Path.Combine(artworkTemp.FullName, "sample.png");
            File.WriteAllBytes(artworkPath, png.ToArray());
            var diskArtwork = PreviewArtwork.Load(artworkPath);
            if (!diskArtwork.IsFrozen || diskArtwork.PixelWidth != 2 || diskArtwork.PixelHeight != 1) return false;
            try { _ = PreviewArtwork.Load("relative.png"); return false; }
            catch (InvalidDataException) { }
        }
        finally { artworkTemp.Delete(recursive: true); }
        if (!artwork.IsFrozen || artwork.PixelWidth != 2 || artwork.PixelHeight != 1) return false;
        window.ApplyPreviewArtwork(artwork);
        preview.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (canvas.Children.Count != 32 ||
            canvas.Children[0] is not System.Windows.Controls.Border { Child: System.Windows.Controls.Canvas artworkCanvas } ||
            artworkCanvas.Children.Count != 3 ||
            artworkCanvas.Children[0] is not System.Windows.Controls.Image { Width: 144, Height: 72 } image ||
            System.Windows.Controls.Canvas.GetTop(image) != 9) return false;
        try { _ = PreviewArtwork.Decode(new byte[33]); return false; }
        catch (InvalidDataException) { }
        var truncated = png.ToArray()[..^12];
        try { _ = PreviewArtwork.Decode(truncated); return false; }
        catch (InvalidDataException) { }
        var oversized = png.ToArray();
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(oversized.AsSpan(16, 4), 2049);
        try { _ = PreviewArtwork.Decode(oversized); return false; }
        catch (InvalidDataException) { }
        var badChecksum = png.ToArray();
        badChecksum[29] ^= 1;
        try { _ = PreviewArtwork.Decode(badChecksum); return false; }
        catch (InvalidDataException) { }
        if (artworkCanvas.Children[0] is not System.Windows.Controls.Image retained || !ReferenceEquals(retained.Source, artwork))
            return false;
        if (!window.TryReadDesignTemplate(out var savedArtworkTemplate) || savedArtworkTemplate is null) return false;
        var artworkPresetTemp = Directory.CreateTempSubdirectory("hadramout-artwork-preset-");
        try
        {
            var store = new LocalVoucherPreviewTemplateStore(artworkPresetTemp.FullName);
            var pixels = MainWindow.CaptureArtworkPixels(artwork);
            store.SaveDesign(savedArtworkTemplate, pixels);
            var loaded = new LocalVoucherPreviewTemplateStore(artworkPresetTemp.FullName).LoadDesign();
            if (loaded.State != VoucherPreviewTemplateLoadState.Loaded || loaded.Template != savedArtworkTemplate ||
                loaded.Artwork is null || !loaded.Artwork.Pixels.SequenceEqual(pixels.Pixels)) return false;
            window.ClearPreviewArtwork();
            var restored = MainWindow.RestoreArtworkPixels(loaded.Artwork);
            window.ApplyPreviewTemplate(loaded.Template!);
            window.ApplyPreviewArtwork(restored);
            preview.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            if (canvas.Children[0] is not System.Windows.Controls.Border { Child: System.Windows.Controls.Canvas restoredCanvas } ||
                restoredCanvas.Children[0] is not System.Windows.Controls.Image restoredImage ||
                !ReferenceEquals(restoredImage.Source, restored) ||
                !MainWindow.CaptureArtworkPixels(restored).Pixels.SequenceEqual(pixels.Pixels)) return false;
        }
        finally { artworkPresetTemp.Delete(recursive: true); }
        window.ApplyPreviewArtwork(artwork);
        // The image remains attached to the synthetic card when paper geometry changes.
        orientation.IsChecked = true;
        if (canvas.Children.Count != 0) return false;
        preview.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (canvas.Children.Count != 30 || canvas.Width != 891 || canvas.Height != 630 ||
            columnsMetric.Text != "5" || rowsMetric.Text != "6" || capacityMetric.Text != "30" ||
            sizeMetric.Text != "297 × 210 mm" ||
            !MatchesArtworkCard(canvas.Children[0], artwork, 144, 72, 9)) return false;
        paper.SelectedIndex = 2;
        cardWidth.Text = "40";
        if (orientation.IsEnabled || orientation.IsChecked != false || canvas.Children.Count != 0) return false;
        preview.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (canvas.Children.Count != 3 || canvas.Width != 174 || canvas.Height != 360 ||
            columnsMetric.Text != "1" || rowsMetric.Text != "3" || capacityMetric.Text != "3" ||
            sizeMetric.Text != "58 × 120 mm" ||
            !MatchesArtworkCard(canvas.Children[0], artwork, 120, 60, 15) ||
            canvas.Children[1] is not System.Windows.Controls.Border
            { Child: System.Windows.Controls.TextBlock { Text: "نموذج" } }) return false;

        if (window.FindName("PreviewCustomPaperPanel") is not System.Windows.Controls.Primitives.UniformGrid customPanel ||
            window.FindName("PreviewCustomPaperWidthInput") is not System.Windows.Controls.TextBox customWidth ||
            window.FindName("PreviewCustomPaperHeightInput") is not System.Windows.Controls.TextBox customHeight ||
            customPanel.Visibility != Visibility.Collapsed) return false;
        paper.SelectedIndex = 4;
        customWidth.Text = "110"; customHeight.Text = "100";
        cardWidth.Text = "40";
        if (customPanel.Visibility != Visibility.Visible || !orientation.IsEnabled ||
            !window.TryReadDesignTemplate(out var customPreset) ||
            customPreset is not { Paper: PreviewPaperKind.Custom, CustomPaperWidth: 110m, CustomPaperHeight: 100m }) return false;
        preview.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (columnsMetric.Text != "2" || rowsMetric.Text != "2" || capacityMetric.Text != "4" ||
            sizeMetric.Text != "110 × 100 mm" || canvas.Children.Count != 4) return false;
        customWidth.Text = "298";
        if (window.TryReadDesignTemplate(out _) || capacityMetric.Text != "—" || canvas.Children.Count != 0) return false;
        window.ApplyPreviewTemplate(customPreset);
        if (customWidth.Text != "110" || customHeight.Text != "100" ||
            !window.TryReadDesignTemplate(out var customRestored) || customRestored != customPreset) return false;
        window.ApplyPreviewTemplate(fullPreset!);
        if (customPanel.Visibility != Visibility.Collapsed || customWidth.Text != "210" || customHeight.Text != "297") return false;

        static bool MatchesArtworkCard(UIElement cell, System.Windows.Media.Imaging.BitmapSource expected,
            double width, double height, double top) =>
            cell is System.Windows.Controls.Border { Child: System.Windows.Controls.Canvas { ClipToBounds: true } card } &&
            card.Children.Count == 3 &&
            card.Children[0] is System.Windows.Controls.Image background &&
            ReferenceEquals(background.Source, expected) && background.Width == width && background.Height == height &&
            System.Windows.Controls.Canvas.GetLeft(background) == 0 &&
            System.Windows.Controls.Canvas.GetTop(background) == top &&
            card.Children[1] is System.Windows.Controls.TextBlock { Text: "مستخدم" } &&
            card.Children[2] is System.Windows.Controls.TextBlock { Text: "مرور" };

        window.ClearPreviewArtwork();
        if (canvas.Children.Count != 0) return false;
        window.ApplyPreviewTemplate(fullPreset!);
        nameRight.Text = "19";
        if (window.TryReadDesignTemplate(out _)) return false;
        preview.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (canvas.Children.Count != 0 || !paperStatus.Text.Contains("مواضع", StringComparison.Ordinal)) return false;
        window.ApplyPreviewTemplate(syntheticPreset);
        if (new[] { nameRight, nameTop, passwordRight, passwordTop }.Any(input => input.Text.Length != 0) ||
            canvas.Children.Count != 0 || palette.SelectedIndex != 0 || fontSize.SelectedIndex != 1 || bold.IsChecked != false) return false;
        resetPreview.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        orientation.IsChecked = true;
        if (canvas.Children.Count != 0) return false;
        preview.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (canvas.Children.Count != 30 || canvas.Width != 891 || canvas.Height != 630) return false;
        paper.SelectedIndex = 2;
        if (orientation.IsEnabled || orientation.IsChecked != false || canvas.Children.Count != 0) return false;
        preview.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (canvas.Children.Count != 3 || canvas.Width != 174 || canvas.Height != 360) return false;
        cardWidth.Text = "40";
        if (canvas.Children.Count != 0) return false;
        preview.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (canvas.Children.Count != 3 ||
            canvas.Children[0] is not System.Windows.Controls.Border { Child: System.Windows.Controls.Canvas narrowSample } ||
            narrowSample.Children.Count != 2 ||
            narrowSample.Children[0] is not System.Windows.Controls.TextBlock { Width: 75 } narrowNameField ||
            System.Windows.Controls.Canvas.GetLeft(narrowNameField) != 30) return false;
        cardWidth.Text = "60";
        preview.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (canvas.Children.Count != 0 || paperStatus.Text == "لم تُحسب المعاينة بعد.") return false;
        resetPreview.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (cardWidth.Text != "48" || paper.SelectedIndex != 0 || !orientation.IsEnabled ||
            canvas.Children.Count != 0 || paperStatus.Text != "لم تُحسب المعاينة بعد.") return false;
        if (window.FindName("PlansCatalogGrid") is not System.Windows.Controls.DataGrid { IsReadOnly: true } ||
            window.FindName("BatchesCatalogGrid") is not System.Windows.Controls.DataGrid { IsReadOnly: true } ||
            window.FindName("PlansCatalogRefresh") is not System.Windows.Controls.Button { IsEnabled: false } ||
            window.FindName("BatchesCatalogRefresh") is not System.Windows.Controls.Button { IsEnabled: false } ||
            window.FindName("CreateLocalPlanButton") is not System.Windows.Controls.Button { IsEnabled: false } ||
            window.FindName("CreateLocalBatchButton") is not System.Windows.Controls.Button { IsEnabled: false } ||
            window.FindName("OpenPlanBatchesButton") is not System.Windows.Controls.Button { IsEnabled: false } ||
            window.FindName("ClearBatchesScopeButton") is not System.Windows.Controls.Button { IsEnabled: false } ||
            window.FindName("PlansServiceFilter") is not System.Windows.Controls.ComboBox { SelectedIndex: 0 } planFilter || planFilter.Items.Count != 5 ||
            window.FindName("BatchesServiceFilter") is not System.Windows.Controls.ComboBox { SelectedIndex: 0 } batchFilter || batchFilter.Items.Count != 4 ||
            window.FindName("SelectedBatchDetails") is not System.Windows.Controls.TextBlock { Text: "لم تُحدد دفعة محلية." } ||
            window.FindName("PlansNext") is not System.Windows.Controls.Button { IsEnabled: false } ||
            window.FindName("BatchesNext") is not System.Windows.Controls.Button { IsEnabled: false } ||
            window.FindName("PrepareVoucherNamesButton") is not System.Windows.Controls.Button { IsEnabled: false } ||
            window.FindName("VoucherCountInput") is not System.Windows.Controls.TextBox { Text: "10" } ||
            window.FindName("VoucherLengthInput") is not System.Windows.Controls.TextBox { Text: "8" } ||
            window.FindName("VoucherAlphabetInput") is not System.Windows.Controls.ComboBox { SelectedIndex: 0 } ||
            window.FindName("VoucherModeInput") is not System.Windows.Controls.ComboBox { SelectedIndex: 0 } mode ||
            mode.Items.Count != 3 ||
            window.FindName("VoucherProtectedFields") is not System.Windows.Controls.StackPanel protectedFields ||
            window.FindName("VoucherDifferentFields") is not System.Windows.Controls.StackPanel differentFields ||
            window.FindName("PrepareVoucherNamesButton") is not System.Windows.Controls.Button prepareButton) return false;
        mode.SelectedIndex = 2;
        if (protectedFields.Visibility != Visibility.Visible || differentFields.Visibility != Visibility.Visible || prepareButton.IsEnabled) return false;
        mode.SelectedIndex = 1;
        if (protectedFields.Visibility != Visibility.Visible || differentFields.Visibility != Visibility.Collapsed || prepareButton.IsEnabled) return false;
        mode.SelectedIndex = 0;
        if (protectedFields.Visibility != Visibility.Collapsed || prepareButton.IsEnabled) return false;
        workspace.SelectedItem = connections;
        if (!ReferenceEquals(workspace.SelectedItem, connections)) return false;
        savedShortcut.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (!savedExpander.IsExpanded || login.Visibility != Visibility.Collapsed ||
            summary.Visibility != Visibility.Visible || sitesCount.Text != "1" || reservedCount.Text != "0" ||
            !ReferenceEquals(workspace.SelectedItem, workspaceDiagnostics)) return false;
        window.ShowLoginResult("127.0.0.1", new RouterConnectionResult("6.49.23 (stable)", true));
        if (!ReferenceEquals(workspace.SelectedItem, overview)) return false;
        workspace.SelectedItem = workspaceServices;
        if (!ReferenceEquals(workspace.SelectedItem, workspaceServices)) return false;
        savedConsent.IsChecked = true;
        um7Shortcut.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (service.SelectedIndex != 2 || savedConsent.IsChecked != false ||
            !serviceExpander.IsExpanded || summary.Visibility != Visibility.Visible || serviceButton.IsEnabled ||
            !ReferenceEquals(workspace.SelectedItem, workspaceDiagnostics))
            return false;
        window.ShowLoginResult("127.0.0.1", new RouterConnectionResult("6.49.23 (stable)", true), tls: true);
        workspace.SelectedItem = workspaceDiagnostics;
        if (!ReferenceEquals(workspace.SelectedItem, workspaceDiagnostics) ||
            !transport.Text.Contains("API-SSL", StringComparison.Ordinal)) return false;
        savedConsent.IsChecked = true;
        toolsShortcut.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (!serviceExpander.IsExpanded || savedConsent.IsChecked != false ||
            summary.Visibility != Visibility.Visible || !transport.Text.Contains("API-SSL", StringComparison.Ordinal)) return false;
        window.ShowLoginResult("127.0.0.1", new RouterConnectionResult("6.49.23 (stable)", true));
        back.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        return login.Visibility == Visibility.Visible && summary.Visibility == Visibility.Collapsed &&
            checkButton.Visibility == Visibility.Visible && remember.Visibility == Visibility.Visible && !remember.IsEnabled &&
            password.Password.Length == 0 && version.Text.Length == 0 &&
            shellRoot.MaxWidth == 680 && window.Width == loginWidth && window.Height == loginHeight &&
            window.Title.Contains("تسجيل الدخول", StringComparison.Ordinal);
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
