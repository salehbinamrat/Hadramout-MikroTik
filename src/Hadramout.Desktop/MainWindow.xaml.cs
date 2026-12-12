using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;
using Hadramout.Infrastructure;
using Hadramout.Core;

namespace Hadramout.Desktop;

public partial class MainWindow : Window
{
    private CancellationTokenSource? activeCheck;
    private bool closeRequested;
    private bool localOperation;
    private bool clearingDirectPassword;
    private int plansPage, batchesPage;
    private bool plansHasNext, batchesHasNext;
    private string plansFilter = "", batchesFilter = "";
    private Guid? batchesPlanScope;
    private (double Width, double Height)? loginSize;
    private readonly ManagedDatabaseSession? database;
    private System.Windows.Media.Imaging.BitmapSource? previewArtwork;
    private TextBlock? previewDragField;
    private VoucherPagePlan? renderedPagePlan;
    private int renderedPageNumber;
    private readonly string?[] previewTemplateLabels = new string?[LocalVoucherTemplateLabelStore.MaxSlot + 1];

    public MainWindow()
    {
        InitializeComponent();
        PrintReferenceGrid.SizeChanged += (_, args) => ArrangePrintReference(args.NewSize.Width);
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape || previewDragField is null) return;
            CancelPreviewDrag();
            args.Handled = true;
        };
        WorkspaceTabs.SelectionChanged += (_, args) =>
        {
            if (ReferenceEquals(args.Source, WorkspaceTabs)) CancelPreviewDrag();
        };
        BuildIdentityText.Text = DescribeBuildIdentity();
        PreviewSampleCountInput.TextChanged += (_, _) => InvalidatePaperPreview();
        PreviewPageNumberInput.TextChanged += (_, _) => InvalidatePaperPreview();
        PreviewPaperInput.SelectionChanged += (_, _) => UpdatePaperOrientation();
        PreviewLandscapeInput.Checked += (_, _) => InvalidatePaperPreview();
        PreviewLandscapeInput.Unchecked += (_, _) => InvalidatePaperPreview();
        foreach (var input in PreviewNumericInputs())
            input.TextChanged += (_, _) => InvalidatePaperPreview();
        PreviewLoginModeInput.SelectionChanged += (_, _) => InvalidatePaperPreview();
        PreviewPaletteInput.SelectionChanged += (_, _) => InvalidatePaperPreview();
        PreviewFontSizeInput.SelectionChanged += (_, _) => InvalidatePaperPreview();
        PreviewBoldInput.Checked += (_, _) => InvalidatePaperPreview();
        PreviewBoldInput.Unchecked += (_, _) => InvalidatePaperPreview();
        foreach (var input in FieldAppearanceInputs())
            input.SelectionChanged += (_, _) => InvalidatePaperPreview();
        PreviewQrEnabledInput.Checked += (_, _) => UpdateQrPreviewActions();
        PreviewQrEnabledInput.Unchecked += (_, _) => UpdateQrPreviewActions();
        PreviewTemplateSlotInput.SelectionChanged += (_, _) =>
        {
            PreviewPresetStatus.Text = "تغير القالب المحدد؛ لم تتغير المعاينة الحالية. اختر الحفظ أو الاستعادة.";
            ShowSelectedTemplateLabel();
            UpdatePreviewPresetActions(IsBusy);
        };
        UpdatePaperOrientation();
        // Attach only after all named controls have been initialized.
        HostInput.TextChanged += ConnectionIdentityChanged;
        PortInput.TextChanged += ConnectionIdentityChanged;
        UsernameInput.TextChanged += ConnectionIdentityChanged;
        CertificateNameInput.TextChanged += ConnectionIdentityChanged;
        PinInput.TextChanged += ConnectionIdentityChanged;
        CaPathInput.TextChanged += ConnectionIdentityChanged;
        PasswordInput.PasswordChanged += DirectPasswordChanged;
        SavedLoginInput.SelectionChanged += (_, _) => UpdateSavedLoginAction();
        ServiceInput.SelectionChanged += SavedServiceChanged;
        OrdinarySavedList.SelectionChanged += OrdinarySavedSelectionChanged;
        LocalRouteInput.Checked += RouteChanged;
        VpnRouteInput.Checked += RouteChanged;
        PlansServiceFilter.SelectionChanged += (_, _) => ResetCatalogPage(false);
        BatchesServiceFilter.SelectionChanged += (_, _) => ResetCatalogPage(true);
        PlanRouterInput.SelectionChanged += (_, _) => UpdateLocalAdminActions();
        PlanNameInput.TextChanged += (_, _) => UpdateLocalAdminActions();
        VoucherCountInput.TextChanged += (_, _) => UpdateLocalAdminActions();
        VoucherLengthInput.TextChanged += (_, _) => UpdateLocalAdminActions();
        VoucherAlphabetInput.SelectionChanged += (_, _) => UpdateLocalAdminActions();
        VoucherModeInput.SelectionChanged += (_, _) => UpdateLocalAdminActions();
        VoucherProfileInput.TextChanged += (_, _) => UpdateLocalAdminActions();
        VoucherGroupInput.TextChanged += (_, _) => UpdateLocalAdminActions();
        VoucherCustomerInput.TextChanged += (_, _) => UpdateLocalAdminActions();
        VoucherOwnerInput.TextChanged += (_, _) => UpdateLocalAdminActions();
        VoucherPasswordLengthInput.TextChanged += (_, _) => UpdateLocalAdminActions();
        VoucherPasswordAlphabetInput.SelectionChanged += (_, _) => UpdateLocalAdminActions();
    }

    internal static string DescribeBuildIdentity()
    {
        var assembly = typeof(MainWindow).Assembly;
        string version = assembly.GetName().Version?.ToString() ?? "unknown";
        string? informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        string revision = "unavailable";
        if (informational is not null)
        {
            int separator = informational.IndexOf('+');
            if (separator >= 0)
            {
                string candidate = informational[(separator + 1)..];
                if ((candidate.Length is 40 or 64) && candidate.All(Uri.IsHexDigit))
                    revision = candidate;
            }
        }
        return $"Build {version} | Commit {revision} | {RuntimeInformation.ProcessArchitecture}" +
            $" | Windows {Environment.OSVersion.Version} | {RuntimeInformation.FrameworkDescription}";
    }

    // A confirmation belongs to the entered endpoint and login identity, not to
    // a subsequently edited target. Do not keep an earlier success visible.
    private void ConnectionIdentityChanged(object sender, TextChangedEventArgs e)
    {

        DiagnosticMetricsText.Text = string.Empty;
        if (!IsBusy)
            ResultText.Text = "تغيرت بيانات الاتصال؛ لا يوجد اتصال نشط.";
    }

    // Ignore programmatic password clearing during an operation so that an
    // internal cleanup does not replace the result or interrupt its progress.
    private void DirectPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (IsBusy || clearingDirectPassword) return;
        HidePassword();

        DiagnosticMetricsText.Text = string.Empty;
        ResultText.Text = "تغيرت بيانات الدخول؛ لا يوجد اتصال نشط.";
    }

    private void ClearDirectPassword()
    {
        clearingDirectPassword = true;
        try { HidePassword(); PasswordInput.Clear(); }
        finally { clearingDirectPassword = false; }
    }

    private void HidePassword()
    {
        RevealedPasswordInput.Clear();
        RevealedPasswordInput.Visibility = Visibility.Collapsed;
        PasswordInput.Visibility = Visibility.Visible;
        PasswordEyeSlash.Visibility = Visibility.Collapsed;
        PasswordEyeButton.ToolTip = "إظهار كلمة المرور";
        System.Windows.Automation.AutomationProperties.SetName(PasswordEyeButton, "إظهار كلمة المرور");
    }

    private void PasswordEye_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy) return;
        if (RevealedPasswordInput.Visibility == Visibility.Visible) { HidePassword(); return; }
        // Explicit user-requested visual disclosure only. WPF uses a managed
        // string for text display; clear the control on hide/deactivation/use.
        RevealedPasswordInput.Text = PasswordInput.Password;
        PasswordInput.Visibility = Visibility.Collapsed;
        RevealedPasswordInput.Visibility = Visibility.Visible;
        PasswordEyeSlash.Visibility = Visibility.Visible;
        PasswordEyeButton.ToolTip = "إخفاء كلمة المرور";
        System.Windows.Automation.AutomationProperties.SetName(PasswordEyeButton, "إخفاء كلمة المرور");
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        CancelPreviewDrag();
        HidePassword();
    }

    private sealed record SavedLoginChoice(SavedRouterProfile Profile, bool Tls)
    {
        public string DisplayName => (Tls ? "API-SSL — " : "API — ") + Profile.DisplayName;
    }

    private void UpdateSavedLoginAction() => SavedLoginButton.IsEnabled =
        !IsBusy && database is not null && SavedLoginInput.SelectedItem is SavedLoginChoice { Profile.HasStoredCredentials: true };

    private void SavedServiceChanged(object sender, SelectionChangedEventArgs e)
    {
        SavedConsent.IsChecked = false;
        if (!IsBusy)
            ResultText.Text = "تغيرت الخدمة المختارة. أكد صلاحية القراءة من جديد؛ لا توجد نتيجة للخدمة الجديدة.";
    }

    internal MainWindow(ManagedDatabaseSession session) : this()
    {
        database = session ?? throw new ArgumentNullException(nameof(session));
        SavedPanel.IsEnabled = true;
        RememberLoginInput.IsEnabled = true;
    }

    private bool IsBusy => activeCheck is not null || localOperation;

    private void RouteChanged(object sender, RoutedEventArgs e)
    {

        ClearDirectPassword();
        RouteHint.Text = VpnRouteInput.IsChecked == true
            ? "استخدم عنوان الراوتر الخاص عبر VPN مشفر متصل مسبقاً؛ البرنامج لا ينشئ النفق."
            : "استخدم عنوان الراوتر الخاص عبر الشبكة المحلية الموثوقة.";
        DiagnosticMetricsText.Text = string.Empty;
        ResultText.Text = "أدخل بيانات الاتصال.";
    }

    internal void ShowLoginResult(string host, RouterConnectionResult result, bool tls = false)
    {
        if (!result.SupportedFamily) return;
        ResetWorkspaceCatalogs();
        ResetLocalInventory("لم تُقرأ البيانات المحلية بعد.");
        ResetServiceObservations();
        SavedRouterInput.SelectedIndex = -1;
        SavedConsent.IsChecked = false;
        ConnectedRouterText.Text = "الراوتر: " + host;
        ConnectedVersionText.Text = "RouterOS: " + result.Version;
        WorkspaceTransportText.Text = tls
            ? "API-SSL: تم التحقق من الشهادة في الفحص الأخير."
            : "API العادي: لم يتم التحقق من هوية الراوتر بشهادة.";
        WorkspaceTabs.SelectedIndex = 0;
        if (ConnectedView.Visibility != Visibility.Visible)
        {
            loginSize = (Width, Height);
            ShellRoot.MaxWidth = double.PositiveInfinity;
            if (WindowState == WindowState.Normal)
            {
                Width = Math.Max(Width, Math.Min(1100, SystemParameters.WorkArea.Width));
                Height = Math.Max(Height, Math.Min(720, SystemParameters.WorkArea.Height));
            }
        }
        Title = "حضرموت مايكروتيك — لوحة العمل";
        HeaderSubtitle.Text = "لوحة العمل • RouterOS v6 / v7";
        LoginForm.Visibility = Visibility.Collapsed;
        ConnectedView.Visibility = Visibility.Visible;
        UpdateSavedActions(IsBusy);
        LocalInventoryButton.IsEnabled = !IsBusy && database is not null;
        WorkspaceRefreshProfilesButton.IsEnabled = LocalInventoryButton.IsEnabled;
        PlansCatalogRefresh.IsEnabled = BatchesCatalogRefresh.IsEnabled = LocalInventoryButton.IsEnabled;
        UpdateLocalAdminActions();
        CheckButton.Visibility = CancelButton.Visibility = Visibility.Collapsed;
        UpdatePreviewPresetActions(IsBusy);
        HidePassword();
    }

    private void ReturnLogin_Click(object sender, RoutedEventArgs e) => ReturnToLogin();

    // Dashboard navigation stays inside the workspace. The separate explicit
    // saved-tool shortcuts retain their existing consent-gated login-form flow.
    private void DashboardConnections_Click(object sender, RoutedEventArgs e)
    {
        if (!IsBusy && ConnectedView.Visibility == Visibility.Visible)
            WorkspaceTabs.SelectedItem = WorkspaceConnectionsTab;
    }

    private void DashboardDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        if (!IsBusy && ConnectedView.Visibility == Visibility.Visible)
            WorkspaceTabs.SelectedItem = WorkspaceDiagnosticsTab;
    }

    private void WorkspaceModule_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || ConnectedView.Visibility != Visibility.Visible ||
            sender is not Button { Tag: string module }) return;
        TabItem? target = module switch
        {
            "cards" => ModuleCards,
            "sessions" => ModuleSessions,
            "monitoring" => ModuleMonitoring,
            "hotspot" => ModuleHotspot,
            "um6" => ModuleUm6,
            "um7" => ModuleUm7,
            "pppoe" => ModulePppoe,
            _ => null
        };
        // Navigation alone never invokes a saved-target read or refresh.
        if (target is not null) WorkspaceTabs.SelectedItem = target;
    }

    private async void WorkspaceRefreshProfiles_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || ConnectedView.Visibility != Visibility.Visible || database is null) return;
        await RefreshProfilesAsync(preserveWorkspaceEvidence: true);
    }

    private void WorkspaceSaved_Click(object sender, RoutedEventArgs e) => OpenSavedTools(services: false);

    private void WorkspaceService_Click(object sender, RoutedEventArgs e) => OpenSavedTools(services: true);

    private void WorkspaceServiceChoice_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || ConnectedView.Visibility != Visibility.Visible ||
            sender is not Button { Tag: string tag } ||
            !int.TryParse(tag, NumberStyles.None, CultureInfo.InvariantCulture, out int index) ||
            index < 0 || index >= ServiceInput.Items.Count)
            return;

        // Select the existing service only. Existing saved TLS selection and
        // explicit isolated-lab consent still gate the read button.
        ServiceInput.SelectedIndex = index;
        OpenSavedTools(services: true);
    }

    private void OpenSavedTools(bool services)
    {
        if (IsBusy) return;
        if (ConnectedView.Visibility != Visibility.Visible) return;
        WorkspaceTabs.SelectedItem = WorkspaceDiagnosticsTab;
        SavedConsent.IsChecked = false;
        SavedExpander.IsExpanded = true;
        if (services)
        {
            ServiceExpander.IsExpanded = true;
            ServiceExpander.BringIntoView();
        }
        else SavedExpander.BringIntoView();
    }

    private void ReturnToLogin()
    {
        if (IsBusy) return;
        CancelPreviewDrag();
        ConnectedView.Visibility = Visibility.Collapsed;
        ResetServiceObservations();
        SavedRouterInput.SelectedIndex = -1;
        ResetWorkspaceCatalogs();
        ResetLocalInventory("لم تُقرأ البيانات المحلية بعد.");
        ShellRoot.MaxWidth = 680;
        if (loginSize is { } size)
        {
            Width = size.Width;
            Height = size.Height;
            loginSize = null;
        }
        Title = "حضرموت مايكروتيك — تسجيل الدخول";
        HeaderSubtitle.Text = "تسجيل الدخول إلى الراوتر • RouterOS v6 / v7";
        ConnectedRouterText.Text = ConnectedVersionText.Text = WorkspaceTransportText.Text = string.Empty;
        LoginForm.Visibility = CheckButton.Visibility = CancelButton.Visibility = Visibility.Visible;
        RememberLoginInput.IsChecked = false;
        SavedLoginInput.SelectedIndex = -1;
        SavedExpander.IsExpanded = ServiceExpander.IsExpanded = false;
        ClearDirectPassword();

        DiagnosticMetricsText.Text = string.Empty;
        DiagnosticsExpander.IsExpanded = false;
        ResultText.Text = "أدخل بيانات الراوتر ثم اضغط اتصال.";
        SetBusy(false);
    }

    private void ResetLocalInventory(string message)
    {
        LocalSitesCount.Text = LocalRoutersCount.Text = LocalBackendsCount.Text =
            LocalPlansCount.Text = LocalBatchesCount.Text = LocalReservedCount.Text = "—";
        LocalInventoryStatus.Text = message;
    }

    internal void ShowLocalInventory(LocalWorkspaceSnapshot snapshot)
    {
        if (ConnectedView.Visibility != Visibility.Visible) return;
        LocalSitesCount.Text = snapshot.Sites.ToString(CultureInfo.InvariantCulture);
        LocalRoutersCount.Text = snapshot.Routers.ToString(CultureInfo.InvariantCulture);
        LocalBackendsCount.Text = snapshot.Backends.ToString(CultureInfo.InvariantCulture);
        LocalPlansCount.Text = snapshot.Plans.ToString(CultureInfo.InvariantCulture);
        LocalBatchesCount.Text = snapshot.Batches.ToString(CultureInfo.InvariantCulture);
        LocalReservedCount.Text = snapshot.ReservedNames.ToString(CultureInfo.InvariantCulture);
        LocalInventoryStatus.Text = "آخر قراءة محلية: " +
            snapshot.ObservedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);
    }

    private async void LocalInventory_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || ConnectedView.Visibility != Visibility.Visible ||
            database is not ManagedDatabaseSession session) return;
        localOperation = true;
        SetBusy(true);
        ResetLocalInventory("جارٍ قراءة الملخص المحلي...");
        try
        {
            var snapshot = await Task.Run(() => LocalWorkspaceInventory.Read(session, session.Generation));
            ShowLocalInventory(snapshot);
        }
        catch (Exception)
        {
            ResetLocalInventory("تعذرت قراءة الملخص المحلي. الأعداد غير معروفة؛ لم يُجرَ اتصال بالراوتر.");
        }
        finally
        {
            localOperation = false;
            SetBusy(false);
            if (closeRequested) Close();
        }
    }

    private void ResetWorkspaceCatalogs()
    {
        PlansCatalogGrid.ItemsSource = BatchesCatalogGrid.ItemsSource = null;
        PlansCatalogStatus.Text = BatchesCatalogStatus.Text = "لم تُقرأ البيانات بعد.";
        plansPage = batchesPage = 0;
        plansHasNext = batchesHasNext = false;
        plansFilter = batchesFilter = "";
        ResetPaperPreview();
        batchesPlanScope = null;
        PlansServiceFilter.SelectedIndex = BatchesServiceFilter.SelectedIndex = 0;
        BatchesScopeText.Text = "جميع الباقات المحلية.";
        PlansSearch.Clear();
        BatchesSearch.Clear();
        PlanNameInput.Clear();
        PlanRouterInput.SelectedIndex = -1;
        PlanWriteStatus.Text = "لم تُنفذ عملية حفظ.";
        VoucherPreparationStatus.Text = "لم تُجهز أسماء بعد.";
        VoucherCountInput.Text = "10";
        VoucherLengthInput.Text = "8";
        VoucherAlphabetInput.SelectedIndex = 0;
        VoucherModeInput.SelectedIndex = 0;
        VoucherPasswordLengthInput.Text = "12";
        VoucherPasswordAlphabetInput.SelectedIndex = 1;
        ClearVoucherProfileFields();
        UpdateLocalAdminActions();
    }

    private void UpdateLocalAdminActions()
    {
        // SelectionChanged can run while XAML is loading.
        if (CreateLocalPlanButton is null || CreateLocalBatchButton is null ||
            PlansPrevious is null || BatchesPrevious is null || PlansNext is null || BatchesNext is null ||
            PlanRouterInput is null || PlanNameInput is null || PlansCatalogGrid is null ||
            ConnectedView is null) return;
        bool ready = !IsBusy && database is not null && ConnectedView.Visibility == Visibility.Visible;
        CreateLocalPlanButton.IsEnabled = ready && PlanRouterInput.SelectedItem is SavedRouterProfile &&
            !string.IsNullOrWhiteSpace(PlanNameInput.Text);
        CreateLocalBatchButton.IsEnabled = ready &&
            PlansCatalogGrid.SelectedItem is LocalWorkspaceCatalogRow row && row.Backend != nameof(BackendKind.Pppoe);
        if (PlanPreviewSlotInput is not null && AssignPlanPreviewButton is not null && OpenPlanPreviewButton is not null &&
            UnassignPlanPreviewButton is not null)
        {
            bool planReady = ready && IsVoucherPlan(PlansCatalogGrid.SelectedItem as LocalWorkspaceCatalogRow);
            PlanPreviewSlotInput.IsEnabled = OpenPlanPreviewButton.IsEnabled = UnassignPlanPreviewButton.IsEnabled = planReady;
            AssignPlanPreviewButton.IsEnabled = planReady &&
                PlanPreviewSlotInput.SelectedIndex is >= 0 and <= LocalVoucherPreviewTemplateStore.MaxAdditionalSlots;
        }
        if (OpenPlanBatchesButton is not null)
            OpenPlanBatchesButton.IsEnabled = ready && PlansCatalogGrid.SelectedItem is LocalWorkspaceCatalogRow selected && selected.Backend != nameof(BackendKind.Pppoe);
        if (ClearBatchesScopeButton is not null)
            ClearBatchesScopeButton.IsEnabled = ready && batchesPlanScope.HasValue;
        PlansPrevious.IsEnabled = ready && plansPage > 0;
        BatchesPrevious.IsEnabled = ready && batchesPage > 0;
        PlansNext.IsEnabled = ready && plansHasNext;
        BatchesNext.IsEnabled = ready && batchesHasNext;
        if (PrepareVoucherNamesButton is not null && VoucherModeInput is not null)
        {
            var mode = (VoucherModeInput.SelectedItem as ComboBoxItem)?.Tag as string;
            var backend = (BatchesCatalogGrid?.SelectedItem as LocalWorkspaceCatalogRow)?.Backend;
            bool protectedMode = mode is "Identical" or "Different";
            VoucherProtectedFields.Visibility = protectedMode ? Visibility.Visible : Visibility.Collapsed;
            VoucherUm6Fields.Visibility = protectedMode && backend == nameof(BackendKind.UserManager6) ? Visibility.Visible : Visibility.Collapsed;
            VoucherUm7Fields.Visibility = protectedMode && backend == nameof(BackendKind.UserManager7) ? Visibility.Visible : Visibility.Collapsed;
            VoucherDifferentFields.Visibility = mode == "Different" ? Visibility.Visible : Visibility.Collapsed;
            PrepareVoucherNamesButton.IsEnabled = ready &&
                TryReadVoucherPreparation(out var candidateRow, out var kind, out _, out _, out var alphabet, out var length) &&
                candidateRow is not null && TryReadVoucherOptions(candidateRow, kind, alphabet, length, out _, out _, out _, out _, out _);
        }
    }

    private void PlanSelection_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (PlanPreviewSlotInput is not null && PlanPreviewScopeText is not null && PlanPreviewStatus is not null)
        {
            PlanPreviewSlotInput.SelectedIndex = -1;
            PlanPreviewScopeText.Text = PlansCatalogGrid?.SelectedItem is LocalWorkspaceCatalogRow row
                ? row.Site + " / " + row.Router + " / " + row.Backend + " / " + row.Plan
                : "اختر باقة محلية للكروت.";
            PlanPreviewStatus.Text = "لم يُقرأ الربط للباقة الحالية.";
        }
        UpdateLocalAdminActions();
    }

    private void PlanPreviewSlot_Changed(object sender, SelectionChangedEventArgs e) => UpdateLocalAdminActions();

    private static bool IsVoucherPlan(LocalWorkspaceCatalogRow? row) =>
        row is not null && row.RouterId != Guid.Empty && row.BackendId != Guid.Empty && row.PlanId != Guid.Empty &&
        row.Backend is nameof(BackendKind.Hotspot) or nameof(BackendKind.UserManager6) or nameof(BackendKind.UserManager7);

    private async void AssignPlanPreview_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || ConnectedView.Visibility != Visibility.Visible ||
            database is not ManagedDatabaseSession session ||
            PlansCatalogGrid.SelectedItem is not LocalWorkspaceCatalogRow row || !IsVoucherPlan(row)) return;
        int slot = PlanPreviewSlotInput.SelectedIndex;
        if (slot is < 0 or > LocalVoucherPreviewTemplateStore.MaxAdditionalSlots) return;
        if (MessageBox.Show("ربط " + DescribePreviewSlot(slot) + " بالباقة " + row.Plan +
            "؟ سيُستبدل الربط السابق فقط دون تغيير تصميم القالب أو بيانات الباقة.",
            "حفظ قالب الباقة", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        Guid generation = session.Generation;
        localOperation = true;
        PlansCatalogGrid.IsEnabled = false;
        SetBusy(true);
        try
        {
            await Task.Run(() => LocalPlanPreviewTemplates.Assign(session, generation,
                row.RouterId, row.BackendId, row.PlanId, slot));
            PlanPreviewStatus.Text = "تم حفظ الربط المحلي: " + DescribePreviewSlot(slot) + ".";
        }
        catch (Exception) { PlanPreviewStatus.Text = "تعذر تأكيد الربط؛ تحقق من حفظ القالب وصلاحيته وأعد قراءة الربط."; }
        finally
        {
            localOperation = false;
            PlansCatalogGrid.IsEnabled = true;
            SetBusy(false);
            if (closeRequested) Close();
        }
    }

    private async void UnassignPlanPreview_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || ConnectedView.Visibility != Visibility.Visible ||
            database is not ManagedDatabaseSession session ||
            PlansCatalogGrid.SelectedItem is not LocalWorkspaceCatalogRow row || !IsVoucherPlan(row)) return;
        if (MessageBox.Show("فك ربط القالب بالباقة " + row.Plan + " على " + row.Router +
            "؟ سيبقى القالب محفوظًا ولن تتغير المعاينة الحالية.",
            "فك ربط القالب", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        Guid generation = session.Generation;
        localOperation = true;
        PlansCatalogGrid.IsEnabled = false;
        SetBusy(true);
        try
        {
            await Task.Run(() => LocalPlanPreviewTemplates.Unassign(session, generation,
                row.RouterId, row.BackendId, row.PlanId));
            if (ReferenceEquals(PlansCatalogGrid.SelectedItem, row))
            {
                PlanPreviewSlotInput.SelectedIndex = -1;
                PlanPreviewStatus.Text = "لا يوجد قالب مرتبط بهذه الباقة؛ لم تتغير المعاينة.";
            }
        }
        catch (Exception) { PlanPreviewStatus.Text = "تعذر فك الربط؛ أعد قراءة الربط للتأكد من حالته."; }
        finally
        {
            localOperation = false;
            PlansCatalogGrid.IsEnabled = true;
            SetBusy(false);
            if (closeRequested) Close();
        }
    }

    private async void OpenPlanPreview_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || ConnectedView.Visibility != Visibility.Visible ||
            database is not ManagedDatabaseSession session ||
            PlansCatalogGrid.SelectedItem is not LocalWorkspaceCatalogRow row || !IsVoucherPlan(row)) return;
        if (MessageBox.Show("فتح القالب المحفوظ للباقة " + row.Plan +
            "؟ سيستبدل المعاينة الحالية غير المحفوظة فقط.",
            "فتح قالب الباقة", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        Guid generation = session.Generation;
        localOperation = true;
        PlansCatalogGrid.IsEnabled = false;
        SetBusy(true);
        bool applied = false;
        try
        {
            var result = await Task.Run(() => LocalPlanPreviewTemplates.Read(session, generation,
                row.RouterId, row.BackendId, row.PlanId));
            if (!ReferenceEquals(PlansCatalogGrid.SelectedItem, row)) return;
            applied = ApplyPlanPreview(result);
            PlanPreviewStatus.Text = result.State switch
            {
                PlanPreviewTemplateState.Loaded when applied => "تم فتح قالب الباقة المحلي.",
                PlanPreviewTemplateState.Unassigned => "لا يوجد قالب مرتبط؛ لم تتغير المعاينة.",
                PlanPreviewTemplateState.InvalidAssignment => "الربط غير صالح؛ لم تتغير المعاينة.",
                PlanPreviewTemplateState.MissingTemplate => "القالب المرتبط غير محفوظ؛ لم تتغير المعاينة.",
                _ => "القالب المرتبط غير صالح؛ لم تتغير المعاينة."
            };
        }
        catch (Exception) { PlanPreviewStatus.Text = "تعذر قراءة قالب الباقة."; }
        finally
        {
            localOperation = false;
            PlansCatalogGrid.IsEnabled = true;
            SetBusy(false);
            if (closeRequested) Close();
        }
        if (applied && !closeRequested) PreviewPaper_Click(sender, e);
    }

    internal bool ApplyPlanPreview(PlanPreviewTemplateResult result)
    {
        if (result.State != PlanPreviewTemplateState.Loaded ||
            result.Slot is not int slot || slot < 0 || slot > LocalVoucherPreviewTemplateStore.MaxAdditionalSlots ||
            result.Design is not { State: VoucherPreviewTemplateLoadState.Loaded, Template: { } template } design)
            return false;
        _ = template.CalculateLayout();
        var artwork = design.Artwork is null ? null : RestoreArtworkPixels(design.Artwork);
        ApplyPreviewTemplate(template);
        if (artwork is not null) ApplyPreviewArtwork(artwork);
        PreviewTemplateSlotInput.SelectedIndex = slot;
        PlanPreviewSlotInput.SelectedIndex = slot;
        PreviewPresetStatus.Text = "تم فتح قالب الباقة: " + DescribePreviewSlot(slot) + ".";
        WorkspaceTabs.SelectedItem = ModulePrint;
        return true;
    }
    private void BatchSelection_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (VoucherProfileInput is not null && VoucherOwnerInput is not null)
            ClearVoucherProfileFields();
        if (SelectedBatchDetails is not null)
            SelectedBatchDetails.Text = BatchesCatalogGrid.SelectedItem is LocalWorkspaceCatalogRow row
                ? row.Site + " / " + row.Router + " / " + row.Backend + " / " + row.Plan +
                    "\nمعرّف الدفعة: " + row.Batch + " — الأسماء المحجوزة في آخر قراءة: " + row.Count.ToString(CultureInfo.InvariantCulture)
                : "لم تُحدد دفعة محلية.";
        UpdateLocalAdminActions();
    }

    private void ClearVoucherProfileFields()
    {
        VoucherProfileInput.Clear();
        VoucherGroupInput.Clear();
        VoucherCustomerInput.Clear();
        VoucherOwnerInput.Clear();
    }

    private bool TryReadVoucherOptions(LocalWorkspaceCatalogRow row, BackendKind kind,
        VoucherAlphabet alphabet, int length, out VoucherGenerationOptions? options,
        out string profile, out string? group, out string? customer, out string? owner)
    {
        options = null; profile = ""; group = customer = owner = null;
        if (VoucherModeInput?.SelectedItem is not ComboBoxItem { Tag: string modeTag } ||
            !Enum.TryParse<VoucherLoginMode>(modeTag, out var mode) || !Enum.IsDefined(mode)) return false;
        if (mode == VoucherLoginMode.UsernameOnly)
        {
            options = new(mode, alphabet, length);
            return true;
        }
        if (SavedRouterInput.ItemsSource?.OfType<SavedRouterProfile>().Any(x => x.RouterId == row.RouterId) != true)
            return false;
        profile = VoucherProfileInput.Text.Trim();
        if (profile.Length == 0) return false;
        if (kind == BackendKind.UserManager6)
        {
            customer = VoucherCustomerInput.Text.Trim();
            owner = VoucherOwnerInput.Text.Trim();
            if (customer.Length == 0 || owner.Length == 0) return false;
        }
        else if (kind == BackendKind.UserManager7)
        {
            group = VoucherGroupInput.Text.Trim();
            if (group.Length == 0) return false;
        }
        if (mode == VoucherLoginMode.Different)
        {
            if (!int.TryParse(VoucherPasswordLengthInput.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int pwLength) ||
                pwLength is < SecureVoucherGenerator.MinimumLength or > SecureVoucherGenerator.MaximumLength ||
                VoucherPasswordAlphabetInput.SelectedItem is not ComboBoxItem { Tag: string tag } ||
                !Enum.TryParse<VoucherAlphabet>(tag, out var pwAlphabet) || !Enum.IsDefined(pwAlphabet)) return false;
            options = new(mode, alphabet, length, pwAlphabet, pwLength);
        }
        else options = new(mode, alphabet, length);
        return true;
    }

    private bool TryReadVoucherPreparation(out LocalWorkspaceCatalogRow? row, out BackendKind kind,
        out Guid batchId, out int count, out VoucherAlphabet alphabet, out int length)
    {
        row = BatchesCatalogGrid?.SelectedItem as LocalWorkspaceCatalogRow;
        kind = default; batchId = default; count = 0; alphabet = default; length = 0;
        return row is not null && Enum.TryParse(row.Backend, out kind) &&
            kind is BackendKind.Hotspot or BackendKind.UserManager6 or BackendKind.UserManager7 &&
            Guid.TryParse(row.Batch, out batchId) && batchId != Guid.Empty &&
            int.TryParse(VoucherCountInput?.Text, NumberStyles.None, CultureInfo.InvariantCulture, out count) &&
            count is >= 1 and <= LocalVoucherBatchPreparation.MaximumNamesPerOperation &&
            VoucherAlphabetInput?.SelectedItem is ComboBoxItem { Tag: string tag } &&
            Enum.TryParse(tag, out alphabet) && Enum.IsDefined(alphabet) &&
            int.TryParse(VoucherLengthInput?.Text, NumberStyles.None, CultureInfo.InvariantCulture, out length) &&
            length is >= SecureVoucherGenerator.MinimumLength and <= SecureVoucherGenerator.MaximumLength;
    }

    private async void PrepareVoucherNames_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || ConnectedView.Visibility != Visibility.Visible ||
            database is not ManagedDatabaseSession session ||
            !TryReadVoucherPreparation(out var row, out var kind, out var batchId,
                out var count, out var alphabet, out var length) || row is null ||
            !TryReadVoucherOptions(row, kind, alphabet, length, out var options,
                out var profile, out var group, out var customer, out var owner) || options is null) return;
        if (MessageBox.Show("حجز " + count.ToString(CultureInfo.InvariantCulture) +
            " أسماء محلياً للباقة " + row.Plan + " في الراوتر " + row.Router +
            " والدفعة " + row.Batch + "\nالنمط: " + ((ComboBoxItem)VoucherModeInput.SelectedItem).Content +
            (options.Mode == VoucherLoginMode.UsernameOnly ? "" : "\nالبروفايل: " + profile +
                (group is null ? "" : "\nالمجموعة: " + group) + (customer is null ? "" : "\nالعميل: " + customer + "\nالمالك: " + owner)) +
            "\nلن تُنشأ حسابات على الراوتر.",
            "تجهيز أسماء محلية", MessageBoxButton.YesNo, MessageBoxImage.Question,
            MessageBoxResult.No) != MessageBoxResult.Yes) return;
        localOperation = true;
        SetBusy(true);
        VoucherPreparationStatus.Text = "جارٍ تجهيز الأسماء محلياً...";
        try
        {
            int reserved = await Task.Run(() => options.Mode == VoucherLoginMode.UsernameOnly
                ? LocalVoucherBatchPreparation.PrepareNames(session, session.Generation, row.RouterId,
                    row.BackendId, kind, row.PlanId, batchId, count, alphabet, length)
                : LocalVoucherBatchPreparation.PrepareProtected(session, session.Generation, row.RouterId,
                    row.BackendId, kind, row.PlanId, batchId, count, options, profile, group, customer, owner));
            InvalidateLocalCatalogs();
            VoucherPreparationStatus.Text = "تم حجز " + reserved.ToString(CultureInfo.InvariantCulture) +
                " أسماء محلياً. حدّث الدفعات لعرض العدد. لم تُنشأ حسابات على الراوتر.";
        }
        catch (Exception)
        {
            InvalidateLocalCatalogs();
            VoucherPreparationStatus.Text = "تعذر تأكيد اكتمال الحجز. حدّث الدفعات وتحقق من الأعداد قبل إعادة العملية.";
        }
        finally
        {
            localOperation = false;
            SetBusy(false);
            if (closeRequested) Close();
        }
    }

    private void UpdatePaperOrientation()
    {
        bool custom = (PreviewPaperInput.SelectedItem as ComboBoxItem)?.Tag is "Custom";
        bool sheet = custom || (PreviewPaperInput.SelectedItem as ComboBoxItem)?.Tag is "A4" or "A5";
        if (!sheet) PreviewLandscapeInput.IsChecked = false;
        PreviewLandscapeInput.IsEnabled = sheet && !IsBusy;
        PreviewCustomPaperPanel.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        InvalidatePaperPreview();
    }

    private TextBox[] PreviewNumericInputs() =>
        [PreviewCustomPaperWidthInput, PreviewCustomPaperHeightInput,
         PreviewCardWidthInput, PreviewCardHeightInput, PreviewMarginInput, PreviewGapInput,
         PreviewNameRightInput, PreviewNameTopInput, PreviewPasswordRightInput, PreviewPasswordTopInput,
         PreviewNameWidthInput, PreviewNameHeightInput, PreviewPasswordWidthInput, PreviewPasswordHeightInput,
         PreviewQrRightInput, PreviewQrTopInput, PreviewQrSizeInput];

    private void ClearPreviewFieldOverrides()
    {
        PreviewNameRightInput.Text = PreviewNameTopInput.Text = "";
        PreviewPasswordRightInput.Text = PreviewPasswordTopInput.Text = "";
        PreviewNameWidthInput.Text = PreviewNameHeightInput.Text = "";
        PreviewPasswordWidthInput.Text = PreviewPasswordHeightInput.Text = "";
    }

    // UI-11 v1.1: tools at the right, preview at the left, stacked on narrow windows.
    internal void ArrangePrintReference(double width)
    {
        bool split = double.IsFinite(width) && width >= 880;
        PrintToolsColumn.Width = new GridLength(1, GridUnitType.Star);
        PrintPreviewColumn.Width = split ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Grid.SetRow(PrintPreviewPanel, split ? 0 : 1);
        Grid.SetColumn(PrintPreviewPanel, split ? 1 : 0);
        PrintToolsPanel.Margin = split ? new Thickness(0, 0, 5, 0) : new Thickness(0);
        PrintPreviewPanel.Margin = split ? new Thickness(5, 0, 0, 0) : new Thickness(0);
    }

    private void InvalidatePaperPreview()
    {
        CancelPreviewDrag();
        CardDetailHost.Child = null;
        CardDetailStatus.Text = "لم تُحسب معاينة الكرت.";
        PaperPreviewCanvas.Children.Clear();
        PreviewColumnsMetric.Text = PreviewRowsMetric.Text = PreviewCapacityMetric.Text = PreviewPaperSizeMetric.Text = "—";
        renderedPagePlan = null;
        renderedPageNumber = 0;
        PreviewPageRangeStatus.Text = "—";
        UpdatePageNavigation(IsBusy);
        PaperPreviewStatus.Text = "لم تُحسب المعاينة بعد.";
    }

    private void ResetPaperPreview_Click(object sender, RoutedEventArgs e) => ResetPaperPreview();

    private void ResetPaperPreview()
    {
        PreviewPaperInput.SelectedIndex = 0;
        PreviewLandscapeInput.IsChecked = false;
        PreviewLoginModeInput.SelectedIndex = 2;
        PreviewCustomPaperWidthInput.Text = "210";
        PreviewCustomPaperHeightInput.Text = "297";
        PreviewSampleCountInput.Text = "";
        PreviewPageNumberInput.Text = "1";
        PreviewCardWidthInput.Text = "48";
        PreviewCardHeightInput.Text = "30";
        PreviewMarginInput.Text = PreviewGapInput.Text = "3";
        ClearPreviewFieldOverrides();
        ResetPreviewStyle();
        ClearPreviewArtwork();
        InvalidatePaperPreview();
        PreviewPresetStatus.Text = "المقاسات الافتراضية؛ لم يتغير القالب المحفوظ.";
        UpdatePreviewPresetActions(IsBusy);
    }

    private void UpdateQrPreviewActions()
    {
        PreviewQrGeometryPanel.IsEnabled = !IsBusy && PreviewQrEnabledInput.IsChecked == true;
        InvalidatePaperPreview();
    }

    private void UpdatePreviewPresetActions(bool busy)
    {
        bool ready = !busy && database is not null && ConnectedView.Visibility == Visibility.Visible;
        PreviewTemplateSlotInput.IsEnabled = ready;
        bool selected = ready && PreviewTemplateSlotInput.SelectedIndex is >= 0 and <= LocalVoucherPreviewTemplateStore.MaxAdditionalSlots;
        SavePreviewPresetButton.IsEnabled = LoadPreviewPresetButton.IsEnabled = selected;
        PreviewTemplateLabelInput.IsEnabled = SavePreviewTemplateLabelButton.IsEnabled = selected;
        ReadPreviewTemplateLabelsButton.IsEnabled = ready;
        if (busy) CancelPreviewDrag();
        CardDetailHost.IsEnabled = !busy;
        PreviewPaperButton.IsEnabled = ResetPaperPreviewButton.IsEnabled = !busy;
        PreviewRequestedPageButton.IsEnabled = PreviewSampleCountInput.IsEnabled = PreviewPageNumberInput.IsEnabled = !busy;
        UpdatePageNavigation(busy);
        PreviewPaperInput.IsEnabled = !busy;
        PreviewMoveFieldInput.IsEnabled = PreviewFieldMovePanel.IsEnabled = PreviewLoginModeInput.IsEnabled = !busy;
        PreviewPaletteInput.IsEnabled = PreviewFontSizeInput.IsEnabled = PreviewBoldInput.IsEnabled = !busy;
        ResetNameAppearanceButton.IsEnabled = ResetPasswordAppearanceButton.IsEnabled = ResetFieldAppearanceButton.IsEnabled = !busy;
        foreach (var input in FieldAppearanceInputs()) input.IsEnabled = !busy;
        PreviewQrEnabledInput.IsEnabled = !busy;
        PreviewQrGeometryPanel.IsEnabled = !busy && PreviewQrEnabledInput.IsChecked == true;
        ChoosePreviewArtworkButton.IsEnabled = !busy && ConnectedView.Visibility == Visibility.Visible;
        ClearPreviewArtworkButton.IsEnabled = !busy && ConnectedView.Visibility == Visibility.Visible && previewArtwork is not null;
        PreviewLandscapeInput.IsEnabled = !busy && PreviewPaperInput.SelectedItem is ComboBoxItem { Tag: "A4" or "A5" or "Custom" };
        foreach (var input in PreviewNumericInputs())
            input.IsEnabled = !busy;
    }

    internal bool TryReadPreviewTemplate(out VoucherPreviewTemplate? template)
    {
        template = null;
        const NumberStyles numberStyle = NumberStyles.AllowDecimalPoint;
        if (PreviewPaperInput.SelectedItem is not ComboBoxItem { Tag: string tag } ||
            !Enum.TryParse<PreviewPaperKind>(tag, out var paper) ||
            !decimal.TryParse(PreviewCardWidthInput.Text, numberStyle, CultureInfo.InvariantCulture, out var width) ||
            !decimal.TryParse(PreviewCardHeightInput.Text, numberStyle, CultureInfo.InvariantCulture, out var height) ||
            !decimal.TryParse(PreviewMarginInput.Text, numberStyle, CultureInfo.InvariantCulture, out var margin) ||
            !decimal.TryParse(PreviewGapInput.Text, numberStyle, CultureInfo.InvariantCulture, out var gap))
            return false;
        var candidate = new VoucherPreviewTemplate(paper, PreviewLandscapeInput.IsChecked == true, width, height, margin, gap);
        if (paper == PreviewPaperKind.Custom)
        {
            if (!decimal.TryParse(PreviewCustomPaperWidthInput.Text, numberStyle, CultureInfo.InvariantCulture, out var cw) ||
                !decimal.TryParse(PreviewCustomPaperHeightInput.Text, numberStyle, CultureInfo.InvariantCulture, out var ch)) return false;
            candidate = candidate with { CustomPaperWidth = cw, CustomPaperHeight = ch };
        }
        try { _ = candidate.CalculateLayout(); }
        catch (ArgumentException) { return false; }
        template = candidate;
        return true;
    }

    internal bool TryReadDesignTemplate(out VoucherPreviewTemplate? template)
    {
        if (!TryReadPreviewTemplate(out var geometry) || geometry is null ||
            !TryReadPreviewDesign(out var design) || design is null)
        {
            template = null;
            return false;
        }
        var candidate = geometry with { Design = design };
        try { _ = candidate.CalculateLayout(); }
        catch (ArgumentException) { template = null; return false; }
        template = candidate;
        return true;
    }

    private bool TryReadPreviewDesign(out VoucherPreviewDesign? design)
    {
        design = null;
        if (!ReadOptional(PreviewNameRightInput.Text, out var nameRight) ||
            !ReadOptional(PreviewNameTopInput.Text, out var nameTop) ||
            !ReadOptional(PreviewPasswordRightInput.Text, out var passwordRight) ||
            !ReadOptional(PreviewPasswordTopInput.Text, out var passwordTop) ||
            !ReadOptional(PreviewNameWidthInput.Text, out var nameWidth) ||
            !ReadOptional(PreviewNameHeightInput.Text, out var nameHeight) ||
            !ReadOptional(PreviewPasswordWidthInput.Text, out var passwordWidth) ||
            !ReadOptional(PreviewPasswordHeightInput.Text, out var passwordHeight) ||
            PreviewPaletteInput.SelectedIndex is < 0 or > 2 ||
            PreviewFontSizeInput.SelectedIndex is < 0 or > 2)
            return false;
        if (!TryReadFieldAppearance(PreviewNameFontInput, PreviewNameWeightInput, PreviewNameAlignInput, out var nameAppearance) ||
            !TryReadFieldAppearance(PreviewPasswordFontInput, PreviewPasswordWeightInput, PreviewPasswordAlignInput, out var passwordAppearance))
            return false;
        VoucherPreviewQrArea? qr = null;
        if (PreviewQrEnabledInput.IsChecked == true)
        {
            if (!decimal.TryParse(PreviewQrRightInput.Text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var qrRight) ||
                !decimal.TryParse(PreviewQrTopInput.Text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var qrTop) ||
                !decimal.TryParse(PreviewQrSizeInput.Text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var qrSize))
                return false;
            qr = new(qrRight, qrTop, qrSize);
        }
        design = new(nameRight, nameTop, passwordRight, passwordTop,
            PreviewPaletteInput.SelectedIndex, 8 + 2 * PreviewFontSizeInput.SelectedIndex, PreviewBoldInput.IsChecked == true)
        {
            NameWidth = nameWidth, NameHeight = nameHeight,
            PasswordWidth = passwordWidth, PasswordHeight = passwordHeight, QrArea = qr,
            NameAppearance = nameAppearance, PasswordAppearance = passwordAppearance
        };
        return true;

        static bool ReadOptional(string text, out decimal? value)
        {
            value = null;
            if (text.Length == 0) return true;
            if (!decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed))
                return false;
            value = parsed;
            return true;
        }
    }

    internal void ApplyPreviewTemplate(VoucherPreviewTemplate template)
    {
        _ = template.CalculateLayout();
        PreviewPaperInput.SelectedItem = PreviewPaperInput.Items.OfType<ComboBoxItem>()
            .Single(item => Equals(item.Tag, template.Paper.ToString()));
        PreviewLandscapeInput.IsChecked = template.Landscape;
        static string Format(decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);
        PreviewCustomPaperWidthInput.Text = Format(template.CustomPaperWidth ?? 210m);
        PreviewCustomPaperHeightInput.Text = Format(template.CustomPaperHeight ?? 297m);
        PreviewCardWidthInput.Text = Format(template.CardWidth);
        PreviewCardHeightInput.Text = Format(template.CardHeight);
        PreviewMarginInput.Text = Format(template.Margin);
        PreviewGapInput.Text = Format(template.Gap);
        ClearPreviewFieldOverrides();
        ResetPreviewStyle();
        if (template.Design is { } design)
        {
            PreviewNameRightInput.Text = design.NameRight is decimal nr ? Format(nr) : "";
            PreviewNameTopInput.Text = design.NameTop is decimal nt ? Format(nt) : "";
            PreviewPasswordRightInput.Text = design.PasswordRight is decimal pr ? Format(pr) : "";
            PreviewPasswordTopInput.Text = design.PasswordTop is decimal pt ? Format(pt) : "";
            PreviewNameWidthInput.Text = design.NameWidth is decimal nw ? Format(nw) : "";
            PreviewNameHeightInput.Text = design.NameHeight is decimal nh ? Format(nh) : "";
            PreviewPasswordWidthInput.Text = design.PasswordWidth is decimal pw ? Format(pw) : "";
            PreviewPasswordHeightInput.Text = design.PasswordHeight is decimal ph ? Format(ph) : "";
            PreviewPaletteInput.SelectedIndex = design.Palette;
            PreviewFontSizeInput.SelectedIndex = (design.FontSize - 8) / 2;
            PreviewBoldInput.IsChecked = design.Bold;
            ApplyFieldAppearance(PreviewNameFontInput, PreviewNameWeightInput, PreviewNameAlignInput, design.NameAppearance);
            ApplyFieldAppearance(PreviewPasswordFontInput, PreviewPasswordWeightInput, PreviewPasswordAlignInput, design.PasswordAppearance);
            if (design.QrArea is { } qr)
            {
                PreviewQrRightInput.Text = Format(qr.Right);
                PreviewQrTopInput.Text = Format(qr.Top);
                PreviewQrSizeInput.Text = Format(qr.Size);
                PreviewQrEnabledInput.IsChecked = true;
            }
        }
        ClearPreviewArtwork();
        InvalidatePaperPreview();
    }

    private async void SavePreviewPreset_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || database is not ManagedDatabaseSession session || ConnectedView.Visibility != Visibility.Visible) return;
        if (!TryReadDesignTemplate(out var template) || template is null)
        {
            PreviewPresetStatus.Text = "المقاسات أو مواضع الحقول أو المظهر غير صالحة؛ لم يتغير القالب المحفوظ.";
            return;
        }
        int slot = PreviewTemplateSlotInput.SelectedIndex;
        if (slot is < 0 or > LocalVoucherPreviewTemplateStore.MaxAdditionalSlots) return;
        var artwork = previewArtwork;
        localOperation = true;
        SetBusy(true);
        try
        {
            var directory = Path.GetDirectoryName(session.DatabasePath) ?? throw new InvalidOperationException();
            await Task.Run(() => new LocalVoucherPreviewTemplateStore(directory, slot).SaveDesign(template,
                artwork is null ? null : CaptureArtworkPixels(artwork)));
            PreviewPresetStatus.Text = "تم حفظ التصميم في " + DescribePreviewSlot(slot) + ".";
        }
        catch (Exception) { PreviewPresetStatus.Text = "تعذر تأكيد حفظ القالب المحلي."; }
        finally
        {
            localOperation = false;
            SetBusy(false);
            if (closeRequested) Close();
        }
    }

    private static string DescribePreviewSlot(int slot) => slot == 0 ? "القالب الافتراضي" :
        "قالب " + slot.ToString(CultureInfo.InvariantCulture);

    private void ShowSelectedTemplateLabel()
    {
        int slot = PreviewTemplateSlotInput.SelectedIndex;
        PreviewTemplateLabelInput.Text = slot >= 0 && slot < previewTemplateLabels.Length
            ? previewTemplateLabels[slot] ?? "" : "";
    }

    private void SetTemplateLabel(int slot, string? name)
    {
        previewTemplateLabels[slot] = name;
        string display = name is null ? DescribePreviewSlot(slot) : DescribePreviewSlot(slot) + " — " + name;
        if (PreviewTemplateSlotInput.Items[slot] is ComboBoxItem item)
            item.Content = display;
        if (PlanPreviewSlotInput.Items[slot] is ComboBoxItem planItem)
            planItem.Content = display;
    }

    internal void ApplyPreviewTemplateLabels(IReadOnlyList<VoucherTemplateLabelResult> labels)
    {
        if (labels.Count != previewTemplateLabels.Length ||
            PreviewTemplateSlotInput.Items.Count != previewTemplateLabels.Length)
            throw new ArgumentException("Unexpected label slot count.", nameof(labels));
        for (int slot = 0; slot < labels.Count; slot++)
        {
            var result = labels[slot];
            SetTemplateLabel(slot, result.State == VoucherTemplateLabelState.Loaded ? result.Name : null);
        }
        ShowSelectedTemplateLabel();
    }

    private async void ReadPreviewTemplateLabels_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || database is not ManagedDatabaseSession session || ConnectedView.Visibility != Visibility.Visible) return;
        localOperation = true;
        SetBusy(true);
        try
        {
            var directory = Path.GetDirectoryName(session.DatabasePath) ?? throw new InvalidOperationException();
            var labels = await Task.Run(() =>
            {
                var store = new LocalVoucherTemplateLabelStore(directory);
                return Enumerable.Range(0, LocalVoucherTemplateLabelStore.MaxSlot + 1).Select(store.Load).ToArray();
            });
            ApplyPreviewTemplateLabels(labels);
            int invalid = labels.Count(label => label.State == VoucherTemplateLabelState.Invalid);
            PreviewTemplateLabelStatus.Text = invalid == 0
                ? "تم تحميل الأسماء المحفوظة؛ لم يتغير التصميم."
                : "تم تحميل الأسماء الصالحة؛ توجد أسماء غير صالحة: " + invalid.ToString(CultureInfo.InvariantCulture) +
                    ". لم تُعد كتابة الملفات.";
        }
        catch (Exception) { PreviewTemplateLabelStatus.Text = "تعذر قراءة الأسماء؛ بقيت القائمة السابقة."; }
        finally
        {
            localOperation = false;
            SetBusy(false);
            if (closeRequested) Close();
        }
    }

    private async void SavePreviewTemplateLabel_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || database is not ManagedDatabaseSession session || ConnectedView.Visibility != Visibility.Visible) return;
        int slot = PreviewTemplateSlotInput.SelectedIndex;
        if (slot is < 0 or > LocalVoucherTemplateLabelStore.MaxSlot) return;
        if (!LocalVoucherTemplateLabelStore.TryNormalize(PreviewTemplateLabelInput.Text, out var name) || name is null)
        {
            PreviewTemplateLabelStatus.Text = "أدخل اسماً صالحاً من 1 إلى 64 حرفاً؛ لم يتغير الاسم المحفوظ.";
            return;
        }
        localOperation = true;
        SetBusy(true);
        try
        {
            var directory = Path.GetDirectoryName(session.DatabasePath) ?? throw new InvalidOperationException();
            await Task.Run(() => new LocalVoucherTemplateLabelStore(directory).Save(slot, name));
            SetTemplateLabel(slot, name);
            ShowSelectedTemplateLabel();
            PreviewTemplateLabelStatus.Text = "تم حفظ اسم " + DescribePreviewSlot(slot) + " دون تعديل تصميمه.";
        }
        catch (Exception) { PreviewTemplateLabelStatus.Text = "تعذر تأكيد حفظ الاسم؛ لم تتغير القائمة."; }
        finally
        {
            localOperation = false;
            SetBusy(false);
            if (closeRequested) Close();
        }
    }

    private async void LoadPreviewPreset_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || database is not ManagedDatabaseSession session || ConnectedView.Visibility != Visibility.Visible) return;
        int slot = PreviewTemplateSlotInput.SelectedIndex;
        if (slot is < 0 or > LocalVoucherPreviewTemplateStore.MaxAdditionalSlots) return;
        localOperation = true;
        SetBusy(true);
        bool applied = false;
        try
        {
            var directory = Path.GetDirectoryName(session.DatabasePath) ?? throw new InvalidOperationException();
            var loaded = await Task.Run(() => new LocalVoucherPreviewTemplateStore(directory, slot).LoadDesign());
            if (loaded.State == VoucherPreviewTemplateLoadState.Loaded && loaded.Template is { } template)
            {
                var artwork = loaded.Artwork is null ? null : RestoreArtworkPixels(loaded.Artwork);
                ApplyPreviewTemplate(template);
                if (artwork is not null) ApplyPreviewArtwork(artwork);
                applied = true;
                PreviewPresetStatus.Text = "تم استعادة التصميم من " + DescribePreviewSlot(slot) + ".";
            }
            else PreviewPresetStatus.Text = loaded.State == VoucherPreviewTemplateLoadState.Missing
                ? "لا يوجد قالب محفوظ؛ لم تتغير المقاسات." : "القالب المحفوظ غير صالح؛ لم تتغير المقاسات.";
        }
        catch (Exception) { PreviewPresetStatus.Text = "تعذر قراءة القالب المحلي."; }
        finally
        {
            localOperation = false;
            SetBusy(false);
            if (closeRequested) Close();
        }
        if (applied && !closeRequested) PreviewPaper_Click(sender, e);
    }

    private async void ChoosePreviewArtwork_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || ConnectedView.Visibility != Visibility.Visible) return;
        var dialog = new OpenFileDialog { Filter = "PNG (*.png)|*.png", CheckFileExists = true,
            Multiselect = false, RestoreDirectory = true, Title = "اختيار صورة خلفية محلية" };
        if (dialog.ShowDialog(this) != true) return;
        string selectedPath = dialog.FileName;
        localOperation = true;
        SetBusy(true);
        bool applied = false;
        try
        {
            var candidate = await Task.Run(() => PreviewArtwork.Load(selectedPath));
            ApplyPreviewArtwork(candidate);
            applied = true;
        }
        catch (Exception)
        {
            PreviewArtworkStatus.Text = "تعذر اعتماد الصورة؛ تحقق من الصيغة والحجم والأبعاد. بقيت الخلفية السابقة دون تغيير.";
        }
        finally
        {
            localOperation = false;
            SetBusy(false);
            if (closeRequested) Close();
        }
        if (applied && !closeRequested) PreviewPaper_Click(sender, e);
    }

    internal static VoucherPreviewArtworkPixels CaptureArtworkPixels(System.Windows.Media.Imaging.BitmapSource artwork)
    {
        if (!artwork.IsFrozen || artwork.Format != System.Windows.Media.PixelFormats.Pbgra32 ||
            artwork.PixelWidth is <= 0 or > VoucherPreviewArtworkPixels.MaxDimension ||
            artwork.PixelHeight is <= 0 or > VoucherPreviewArtworkPixels.MaxDimension)
            throw new ArgumentException("Invalid normalized artwork.", nameof(artwork));
        int stride = checked(artwork.PixelWidth * 4);
        var pixels = new byte[checked(stride * artwork.PixelHeight)];
        artwork.CopyPixels(pixels, stride, 0);
        return new(artwork.PixelWidth, artwork.PixelHeight, pixels);
    }

    internal static System.Windows.Media.Imaging.BitmapSource RestoreArtworkPixels(VoucherPreviewArtworkPixels artwork)
    {
        if (!artwork.IsValid) throw new ArgumentException("Invalid persisted artwork.", nameof(artwork));
        var result = System.Windows.Media.Imaging.BitmapSource.Create(artwork.Width, artwork.Height, 96, 96,
            System.Windows.Media.PixelFormats.Pbgra32, null, artwork.Pixels, checked(artwork.Width * 4));
        result.Freeze();
        return result;
    }

    internal void ApplyPreviewArtwork(System.Windows.Media.Imaging.BitmapSource artwork)
    {
        ArgumentNullException.ThrowIfNull(artwork);
        if (!artwork.IsFrozen || artwork.PixelWidth is <= 0 or > PreviewArtwork.MaxDimension ||
            artwork.PixelHeight is <= 0 or > PreviewArtwork.MaxDimension)
            throw new ArgumentException("Unvalidated artwork.", nameof(artwork));
        previewArtwork = artwork;
        PreviewArtworkStatus.Text = "خلفية المعاينة: " + artwork.PixelWidth.ToString(CultureInfo.InvariantCulture) +
            " × " + artwork.PixelHeight.ToString(CultureInfo.InvariantCulture) + " px";
        InvalidatePaperPreview();
        UpdatePreviewPresetActions(IsBusy);
    }

    internal void ClearPreviewArtwork()
    {
        previewArtwork = null;
        PreviewArtworkStatus.Text = "لا توجد صورة خلفية.";
        ClearPreviewArtworkButton.IsEnabled = false;
        InvalidatePaperPreview();
    }

    private void ClearPreviewArtwork_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || ConnectedView.Visibility != Visibility.Visible) return;
        ClearPreviewArtwork();
        PreviewPaper_Click(sender, e);
    }

    internal bool NudgePreviewField(bool password, int horizontal, int vertical)
    {
        if (!TryReadDesignTemplate(out var template) || template?.Design is not { } design) return false;
        var layout = template.CalculateLayout();
        var bounds = design.CalculateBounds(layout);
        VoucherFieldBounds moved;
        try { moved = VoucherFieldPlacement.Nudge(layout.CardWidth, layout.CardHeight,
            password ? bounds.Password : bounds.Name, horizontal, vertical); }
        catch (ArgumentException) { return false; }
        ApplyPreviewFieldPosition(password, layout, moved);
        return true;
    }

    private void ApplyPreviewFieldPosition(bool password, VoucherPaperLayout layout, VoucherFieldBounds moved)
    {
        static string Format(decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);
        var right = password ? PreviewPasswordRightInput : PreviewNameRightInput;
        var top = password ? PreviewPasswordTopInput : PreviewNameTopInput;
        right.Text = Format(layout.CardWidth - moved.Left - moved.Width);
        top.Text = Format(moved.Top);
    }

    internal bool MovePreviewField(bool password, decimal left, decimal top)
    {
        if (!TryReadDesignTemplate(out var template) || template?.Design is not { } design) return false;
        var layout = template.CalculateLayout();
        var bounds = design.CalculateBounds(layout);
        VoucherFieldBounds moved;
        try { moved = VoucherFieldPlacement.MoveTo(layout.CardWidth, layout.CardHeight,
            password ? bounds.Password : bounds.Name, left, top); }
        catch (ArgumentException) { return false; }
        ApplyPreviewFieldPosition(password, layout, moved);
        return true;
    }

    private void CancelPreviewDrag()
    {
        if (previewDragField is not { } field) return;
        previewDragField = null;
        if (field.IsMouseCaptured) field.ReleaseMouseCapture();
    }

    private void AttachPreviewDrag(Canvas sample, TextBlock field, bool password,
        VoucherFieldBounds bounds, VoucherPaperLayout layout, double scale)
    {
        Point start = default;
        bool movedPointer = false;
        VoucherFieldBounds pending = bounds;
        field.Cursor = Cursors.SizeAll;
        field.MouseLeftButtonDown += (_, args) =>
        {
            if (IsBusy || ConnectedView.Visibility != Visibility.Visible ||
                !ReferenceEquals(CardDetailHost.Child, sample) || previewDragField is not null) return;
            start = args.GetPosition(sample);
            movedPointer = false;
            pending = bounds;
            if (!field.CaptureMouse()) return;
            previewDragField = field;
            PreviewMoveFieldInput.SelectedIndex = password ? 1 : 0;
            args.Handled = true;
        };
        bool UpdatePosition(Point point)
        {
            if (!ReferenceEquals(previewDragField, field) || !ReferenceEquals(CardDetailHost.Child, sample) ||
                IsBusy || ConnectedView.Visibility != Visibility.Visible) return false;
            double dx = (point.X - start.X) / scale, dy = (point.Y - start.Y) / scale;
            if (!double.IsFinite(dx) || !double.IsFinite(dy)) return false;
            movedPointer |= Math.Abs(dx) >= 0.1 || Math.Abs(dy) >= 0.1;
            if (!movedPointer) return true;
            pending = VoucherFieldPlacement.MoveTo(layout.CardWidth, layout.CardHeight, bounds,
                bounds.Left + (decimal)Math.Clamp(dx, -1000, 1000),
                bounds.Top + (decimal)Math.Clamp(dy, -1000, 1000));
            Canvas.SetLeft(field, (double)pending.Left * scale);
            Canvas.SetTop(field, (double)pending.Top * scale);
            return true;
        }
        field.MouseMove += (_, args) =>
        {
            if (!ReferenceEquals(previewDragField, field)) return;
            if (args.LeftButton != MouseButtonState.Pressed || !UpdatePosition(args.GetPosition(sample)))
                CancelPreviewDrag();
            else args.Handled = true;
        };
        field.MouseLeftButtonUp += (_, args) =>
        {
            if (!ReferenceEquals(previewDragField, field)) return;
            bool valid = UpdatePosition(args.GetPosition(sample));
            CancelPreviewDrag();
            args.Handled = true;
            // A click or a cancelled drag never rewrites automatic coordinates.
            if (!valid || !movedPointer || pending == bounds) return;
            if (MovePreviewField(password, pending.Left, pending.Top))
                PreviewPaper_Click(field, new RoutedEventArgs());
        };
        field.LostMouseCapture += (_, _) =>
        {
            if (ReferenceEquals(previewDragField, field)) previewDragField = null;
            Canvas.SetLeft(field, (double)bounds.Left * scale);
            Canvas.SetTop(field, (double)bounds.Top * scale);
        };
    }

    private void NudgePreviewField_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || ConnectedView.Visibility != Visibility.Visible ||
            sender is not Button { Tag: string direction }) return;
        var delta = direction switch
        {
            "Right" => (1, 0), "Left" => (-1, 0), "Up" => (0, -1), "Down" => (0, 1), _ => (0, 0)
        };
        if (!NudgePreviewField(PreviewMoveFieldInput.SelectedIndex == 1, delta.Item1, delta.Item2))
        {
            PaperPreviewStatus.Text = "صحح مواضع وأبعاد الحقول قبل التحريك.";
            return;
        }
        PreviewPaper_Click(sender, e);
    }

    internal void ResetSelectedPreviewField(bool password)
    {
        if (password)
        {
            PreviewPasswordRightInput.Text = PreviewPasswordTopInput.Text = "";
            PreviewPasswordWidthInput.Text = PreviewPasswordHeightInput.Text = "";
        }
        else
        {
            PreviewNameRightInput.Text = PreviewNameTopInput.Text = "";
            PreviewNameWidthInput.Text = PreviewNameHeightInput.Text = "";
        }
        InvalidatePaperPreview();
    }

    private void ResetSelectedPreviewField_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || ConnectedView.Visibility != Visibility.Visible) return;
        ResetSelectedPreviewField(PreviewMoveFieldInput.SelectedIndex == 1);
        PreviewPaper_Click(sender, e);
    }

    private void ResetPreviewFields_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || ConnectedView.Visibility != Visibility.Visible) return;
        ClearPreviewFieldOverrides();
        PreviewPaper_Click(sender, e);
    }

    private void UpdatePageNavigation(bool busy)
    {
        PreviewPreviousPageButton.IsEnabled = !busy && renderedPagePlan is not null && renderedPageNumber > 1;
        PreviewNextPageButton.IsEnabled = !busy && renderedPagePlan is not null && renderedPageNumber < renderedPagePlan.PageCount;
    }

    private void PreviewAdjacentPage_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || ConnectedView.Visibility != Visibility.Visible || renderedPagePlan is null ||
            sender is not Button { Tag: string direction }) return;
        int target = renderedPageNumber + (direction == "Next" ? 1 : direction == "Previous" ? -1 : 0);
        if (target == renderedPageNumber || target < 1 || target > renderedPagePlan.PageCount) return;
        PreviewPageNumberInput.Text = target.ToString(CultureInfo.InvariantCulture);
        PreviewPaper_Click(sender, e);
    }

    private void PreviewPaper_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || ConnectedView.Visibility != Visibility.Visible) return;
        InvalidatePaperPreview();
        if (!TryReadPreviewTemplate(out var template) || template is null)
        {
            PaperPreviewStatus.Text = "المقاسات أو الهوامش غير صالحة؛ استخدم الأرقام الإنجليزية والنقطة العشرية.";
            return;
        }
        VoucherPaperLayout layout = template.CalculateLayout();
        if (!TryReadSyntheticFieldBounds(layout, out var nameBounds, out var passwordBounds, out var qrBounds))
        {
            PaperPreviewStatus.Text = "مواضع أو أبعاد الحقول أو مساحة QR غير صالحة أو تتجاوز حدود الكرت. استخدم الأرقام الإنجليزية والنقطة العشرية.";
            return;
        }

        if (PreviewLoginModeInput.SelectedItem is not ComboBoxItem { Tag: string modeTag } ||
            !Enum.TryParse<VoucherLoginMode>(modeTag, out var mode) || !Enum.IsDefined(mode))
        {
            PaperPreviewStatus.Text = "اختر نمط الكرت للمعاينة.";
            return;
        }
        int sampleCount = layout.Capacity;
        if (PreviewSampleCountInput.Text.Length != 0 &&
            (!int.TryParse(PreviewSampleCountInput.Text, NumberStyles.None, CultureInfo.InvariantCulture, out sampleCount) ||
             sampleCount is < 1 or > VoucherPagePlan.MaxSampleCount))
        {
            PaperPreviewStatus.Text = "عدد الكروت التجريبي يجب أن يكون من 1 إلى 10000.";
            return;
        }
        var plan = new VoucherPagePlan(template, sampleCount);
        if (!int.TryParse(PreviewPageNumberInput.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int pageNumber) ||
            pageNumber < 1 || pageNumber > plan.PageCount)
        {
            PaperPreviewStatus.Text = "رقم الصفحة يجب أن يكون من 1 إلى " + plan.PageCount.ToString(CultureInfo.InvariantCulture) + ".";
            return;
        }
        var range = plan.GetPage(pageNumber);
        var presentation = VoucherSamplePresentation.ForMode(mode);
        var style = ReadPreviewStyle();
        // Draw the entire nominal page at a fixed mm-to-DIP ratio. No printer,
        // voucher records, credentials or filesystem writes are involved.
        const double scale = 3.0;
        const double detailScale = 6.0;
        CardDetailHost.Width = (double)layout.CardWidth * detailScale;
        CardDetailHost.Height = (double)layout.CardHeight * detailScale;
        CardDetailHost.Background = style.Card;
        CardDetailHost.Child = CreateSyntheticFieldPreview(nameBounds, passwordBounds, detailScale, style, layout,
            previewArtwork, presentation, qrBounds, interactive: true);
        bool qrOverlap = qrBounds is { } qr &&
            (VoucherFieldPlacement.Overlaps(qr, nameBounds) ||
             (presentation.PasswordLabel is not null && VoucherFieldPlacement.Overlaps(qr, passwordBounds)));
        CardDetailStatus.Text = qrOverlap
            ? "تنبيه: تتداخل مساحة QR مع حقل ظاهر. عدّل الموضع أو الحجم."
            : presentation.PasswordLabel is not null && VoucherFieldPlacement.Overlaps(nameBounds, passwordBounds)
                ? "تنبيه: يتداخل حقلا المستخدم والمرور. حرّك أحدهما لتفادي حجب البيانات."
                : "معاينة مكبّرة فقط؛ اسحب الحقل الظاهر أو استخدم أزرار التحريك.";
        PaperPreviewCanvas.Width = (double)layout.PaperWidth * scale;
        PaperPreviewCanvas.Height = (double)layout.PaperHeight * scale;
        for (int offset = 0; offset < range.Count; offset++)
        {
            var position = plan.GetCell(range.FirstOrdinal + offset).Bounds;
            var cell = new Border
            {
                Width = (double)layout.CardWidth * scale,
                Height = (double)layout.CardHeight * scale,
                BorderBrush = style.Border,
                BorderThickness = new Thickness(1),
                Background = style.Card,
                ClipToBounds = true,
                Child = offset == 0 ? CreateSyntheticFieldPreview(nameBounds, passwordBounds, scale, style, layout, previewArtwork, presentation, qrBounds) : new TextBlock
                {
                    Text = "نموذج",
                    Foreground = style.Ink,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 10
                }
            };
            Canvas.SetLeft(cell, (double)position.Left * scale);
            Canvas.SetTop(cell, (double)position.Top * scale);
            PaperPreviewCanvas.Children.Add(cell);
        }
        renderedPagePlan = plan;
        renderedPageNumber = pageNumber;
        PreviewPageRangeStatus.Text = FormattableString.Invariant(
            $"صفحة {pageNumber} من {plan.PageCount} | الكروت {range.FirstOrdinal}–{range.FirstOrdinal + range.Count - 1} من {plan.Count} | بهذه الصفحة {range.Count}");
        UpdatePageNavigation(false);
        PreviewColumnsMetric.Text = layout.Columns.ToString(CultureInfo.InvariantCulture);
        PreviewRowsMetric.Text = layout.Rows.ToString(CultureInfo.InvariantCulture);
        PreviewCapacityMetric.Text = layout.Capacity.ToString(CultureInfo.InvariantCulture);
        PreviewPaperSizeMetric.Text = layout.PaperWidth.ToString(CultureInfo.InvariantCulture) + " × " +
            layout.PaperHeight.ToString(CultureInfo.InvariantCulture) + " mm";
        PaperPreviewStatus.Text = layout.Columns.ToString(CultureInfo.InvariantCulture) + " أعمدة × " +
            layout.Rows.ToString(CultureInfo.InvariantCulture) + " صفوف = " +
            layout.Capacity.ToString(CultureInfo.InvariantCulture) + " كرتاً تجريبياً لكل صفحة/مقطع.";
    }

    private bool TryReadSyntheticFieldBounds(VoucherPaperLayout layout,
        out VoucherFieldBounds nameBounds, out VoucherFieldBounds passwordBounds, out VoucherFieldBounds? qrBounds)
    {
        nameBounds = passwordBounds = default;
        qrBounds = null;
        if (!TryReadPreviewDesign(out var design) || design is null) return false;
        try
        {
            (nameBounds, passwordBounds) = design.CalculateBounds(layout);
            qrBounds = design.QrArea?.CalculateBounds(layout);
            return true;
        }
        catch (ArgumentException) { return false; }
    }

    private ComboBox[] FieldAppearanceInputs() =>
        [PreviewNameFontInput, PreviewNameWeightInput, PreviewNameAlignInput,
         PreviewPasswordFontInput, PreviewPasswordWeightInput, PreviewPasswordAlignInput];

    private static bool TryReadFieldAppearance(ComboBox size, ComboBox weight, ComboBox align,
        out VoucherFieldAppearance? appearance)
    {
        appearance = null;
        if (size.SelectedIndex is < 0 or > 5 || weight.SelectedIndex is < 0 or > 2 ||
            align.SelectedIndex is < 0 or > 3) return false;
        if (size.SelectedIndex == 0 && weight.SelectedIndex == 0 && align.SelectedIndex == 0) return true;
        appearance = new(size.SelectedIndex == 0 ? null : 6 + size.SelectedIndex * 2,
            weight.SelectedIndex == 0 ? null : weight.SelectedIndex == 2,
            align.SelectedIndex == 0 ? null : align.SelectedIndex - 1);
        return true;
    }

    private static void ApplyFieldAppearance(ComboBox size, ComboBox weight, ComboBox align, VoucherFieldAppearance? appearance)
    {
        size.SelectedIndex = appearance?.Size is int s ? (s - 6) / 2 : 0;
        weight.SelectedIndex = appearance?.Bold is bool b ? (b ? 2 : 1) : 0;
        align.SelectedIndex = appearance?.Alignment is int a ? a + 1 : 0;
    }

    private void ResetFieldAppearance_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || ConnectedView.Visibility != Visibility.Visible ||
            sender is not Button { Tag: string scope } || scope is not ("Name" or "Password" or "All")) return;
        if (scope is "Name" or "All")
            ApplyFieldAppearance(PreviewNameFontInput, PreviewNameWeightInput, PreviewNameAlignInput, null);
        if (scope is "Password" or "All")
            ApplyFieldAppearance(PreviewPasswordFontInput, PreviewPasswordWeightInput, PreviewPasswordAlignInput, null);
        InvalidatePaperPreview();
    }

    private sealed record PreviewStyle(System.Windows.Media.Brush Card, System.Windows.Media.Brush Ink,
        System.Windows.Media.Brush Field, System.Windows.Media.Brush Border,
        (int Size, bool Bold, int? Alignment) Name, (int Size, bool Bold, int? Alignment) Password);

    private void ResetPreviewStyle()
    {
        PreviewPaletteInput.SelectedIndex = 0;
        PreviewFontSizeInput.SelectedIndex = 1;
        PreviewBoldInput.IsChecked = false;
        foreach (var input in FieldAppearanceInputs()) input.SelectedIndex = 0;
        PreviewQrEnabledInput.IsChecked = false;
        PreviewQrRightInput.Text = "1";
        PreviewQrTopInput.Text = "1";
        PreviewQrSizeInput.Text = "10";
    }

    private PreviewStyle ReadPreviewStyle()
    {
        var brushes = PreviewPaletteInput.SelectedIndex switch
        {
            1 => (System.Windows.Media.Brushes.Navy, System.Windows.Media.Brushes.White,
                System.Windows.Media.Brushes.DarkBlue, System.Windows.Media.Brushes.Navy),
            2 => (System.Windows.Media.Brushes.Ivory, System.Windows.Media.Brushes.Black,
                System.Windows.Media.Brushes.Beige, System.Windows.Media.Brushes.Black),
            _ => (System.Windows.Media.Brushes.White, System.Windows.Media.Brushes.Navy,
                System.Windows.Media.Brushes.AliceBlue, System.Windows.Media.Brushes.Navy)
        };
        // Called only after the current complete draft has passed validation.
        if (!TryReadPreviewDesign(out var design) || design is null)
            throw new InvalidOperationException("Preview appearance is invalid.");
        return new PreviewStyle(brushes.Item1, brushes.Item2, brushes.Item3, brushes.Item4,
            design.ResolveAppearance(false), design.ResolveAppearance(true));
    }

    private Canvas CreateSyntheticFieldPreview(VoucherFieldBounds nameBounds,
        VoucherFieldBounds passwordBounds, double scale, PreviewStyle style, VoucherPaperLayout layout,
        System.Windows.Media.Imaging.BitmapSource? artwork, VoucherSamplePresentation presentation, VoucherFieldBounds? qrBounds, bool interactive = false)
    {
        // Only the first sample is detailed. Keep the remaining paper preview lightweight.
        var sample = new Canvas { FlowDirection = FlowDirection.LeftToRight, ClipToBounds = true };
        if (artwork is not null)
        {
            var fit = VoucherArtworkFit.Contain(layout.CardWidth, layout.CardHeight, artwork.PixelWidth, artwork.PixelHeight);
            var image = new Image
            {
                Source = artwork,
                Width = (double)fit.Width * scale, Height = (double)fit.Height * scale,
                Stretch = System.Windows.Media.Stretch.Uniform,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(image, (double)fit.Left * scale);
            Canvas.SetTop(image, (double)fit.Top * scale);
            sample.Children.Add(image);
        }
        AddField(presentation.UserLabel, nameBounds, false);
        if (presentation.PasswordLabel is { } passwordLabel) AddField(passwordLabel, passwordBounds, true);
        if (qrBounds is { } qr)
        {
            // Deliberately no simulated matrix or usable QR payload.
            var marker = new Border
            {
                Width = (double)qr.Width * scale, Height = (double)qr.Height * scale,
                BorderThickness = new Thickness(1), BorderBrush = System.Windows.Media.Brushes.Black,
                Background = System.Windows.Media.Brushes.White, IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Text = "QR", Foreground = System.Windows.Media.Brushes.Black,
                    FontSize = interactive ? 12 : 8, HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            Canvas.SetLeft(marker, (double)qr.Left * scale);
            Canvas.SetTop(marker, (double)qr.Top * scale);
            sample.Children.Add(marker);
        }
        return sample;

        void AddField(string label, VoucherFieldBounds bounds, bool password)
        {
            var appearance = password ? style.Password : style.Name;
            var field = new TextBlock
            {
                Text = label,
                Width = (double)bounds.Width * scale,
                Height = (double)bounds.Height * scale,
                FlowDirection = FlowDirection.RightToLeft,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Background = style.Field,
                Foreground = style.Ink,
                FontSize = interactive ? appearance.Size * 2 : appearance.Size,
                FontWeight = appearance.Bold ? FontWeights.Bold : FontWeights.Normal
            };
            if (appearance.Alignment is int alignment)
                field.TextAlignment = alignment switch { 0 => TextAlignment.Left, 1 => TextAlignment.Center, _ => TextAlignment.Right };
            Canvas.SetLeft(field, (double)bounds.Left * scale);
            Canvas.SetTop(field, (double)bounds.Top * scale);
            sample.Children.Add(field);
            if (interactive) AttachPreviewDrag(sample, field, password, bounds, layout, scale);
        }
    }

    private void OpenPlans_Click(object sender, RoutedEventArgs e)
    {
        if (!IsBusy && ConnectedView.Visibility == Visibility.Visible)
            WorkspaceTabs.SelectedItem = ModulePlans;
    }

    private void ResetCatalogPage(bool batches)
    {
        if (batches)
        {
            BatchesCatalogGrid.ItemsSource = null;
            batchesPage = 0; batchesHasNext = false; batchesFilter = "";
            BatchesCatalogStatus.Text = "تغير نطاق العرض؛ حدّث القائمة المحلية.";
        }
        else
        {
            PlansCatalogGrid.ItemsSource = null;
            plansPage = 0; plansHasNext = false; plansFilter = "";
            PlansCatalogStatus.Text = "تغير نطاق العرض؛ حدّث القائمة المحلية.";
        }
        UpdateLocalAdminActions();
    }

    private async void OpenPlanBatches_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || ConnectedView.Visibility != Visibility.Visible ||
            database is not ManagedDatabaseSession session ||
            PlansCatalogGrid.SelectedItem is not LocalWorkspaceCatalogRow row ||
            row.PlanId == Guid.Empty || row.Backend == nameof(BackendKind.Pppoe)) return;
        batchesPlanScope = row.PlanId;
        BatchesServiceFilter.SelectedIndex = 0;
        BatchesSearch.Clear();
        BatchesScopeText.Text = "دفعات الباقة المحددة فقط: " + row.Site + " / " + row.Router + " / " + row.Backend + " / " + row.Plan;
        ResetCatalogPage(true);
        WorkspaceTabs.SelectedItem = ModuleCards;
        await LoadWorkspaceCatalogAsync(session, true, 0, "");
    }

    private void ClearBatchesScope_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || ConnectedView.Visibility != Visibility.Visible) return;
        batchesPlanScope = null;
        BatchesScopeText.Text = "جميع الباقات المحلية.";
        ResetCatalogPage(true);
    }

    private async void WorkspaceCatalog_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || ConnectedView.Visibility != Visibility.Visible ||
            database is not ManagedDatabaseSession session || sender is not Button { Tag: string tag }) return;
        if (tag is not ("plans" or "batches" or "plans:previous" or "plans:next" or "batches:previous" or "batches:next")) return;
        bool batches = tag.StartsWith("batches", StringComparison.Ordinal);
        string search = (batches ? BatchesSearch : PlansSearch).Text;
        int page = batches ? batchesPage : plansPage;
        string priorSearch = batches ? batchesFilter : plansFilter;
        if (search != priorSearch || !tag.Contains(':')) page = 0;
        else if (tag.EndsWith(":previous", StringComparison.Ordinal)) page = Math.Max(0, page - 1);
        else if (batches ? batchesHasNext : plansHasNext) page++;
        else return;
        await LoadWorkspaceCatalogAsync(session, batches, page, search);
    }

    private async Task LoadWorkspaceCatalogAsync(ManagedDatabaseSession session, bool batches, int page, string search)
    {
        var grid = batches ? BatchesCatalogGrid : PlansCatalogGrid;
        var status = batches ? BatchesCatalogStatus : PlansCatalogStatus;
        localOperation = true;
        SetBusy(true);
        grid.ItemsSource = null;
        status.Text = "جارٍ القراءة المحلية...";
        try
        {
            string? backendTag = ((batches ? BatchesServiceFilter : PlansServiceFilter).SelectedItem as ComboBoxItem)?.Tag as string;
            BackendKind? backend = Enum.TryParse<BackendKind>(backendTag, out var parsed) ? parsed : null;
            Guid? planScope = batches ? batchesPlanScope : null;
            var result = await Task.Run(() => LocalWorkspaceCatalog.ReadPage(session, session.Generation, batches, page, search, backend, planScope));
            grid.ItemsSource = result.Rows;
            if (batches) { batchesPage = page; batchesFilter = search; batchesHasNext = result.HasNext; }
            else { plansPage = page; plansFilter = search; plansHasNext = result.HasNext; }
            status.Text = "الصفحة " + (page + 1).ToString(CultureInfo.InvariantCulture) +
                " — السجلات المعروضة: " + result.Rows.Count.ToString(CultureInfo.InvariantCulture) +
                (result.HasNext ? " — توجد صفحة أخرى." : " — نهاية النتائج.");
        }
        catch (Exception)
        {
            grid.ItemsSource = null;
            if (batches) { batchesPage = 0; batchesHasNext = false; batchesFilter = ""; }
            else { plansPage = 0; plansHasNext = false; plansFilter = ""; }
            status.Text = "تعذرت القراءة المحلية؛ لم تُعرض نتائج جزئية.";
        }
        finally
        {
            localOperation = false;
            SetBusy(false);
            if (closeRequested) Close();
        }
    }

    private async void CreateLocalPlan_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || ConnectedView.Visibility != Visibility.Visible ||
            database is not ManagedDatabaseSession session ||
            PlanRouterInput.SelectedItem is not SavedRouterProfile router ||
            PlanBackendInput.SelectedItem is not ComboBoxItem { Tag: string tag } ||
            !Enum.TryParse<BackendKind>(tag, out var kind)) return;
        string name = PlanNameInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(name)) return;
        if (MessageBox.Show("حفظ باقة محلية باسم " + name + " للراوتر " + router.DisplayName +
            " والخدمة " + tag + "؟ لن تتغير إعدادات الراوتر.",
            "إضافة باقة محلية", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        localOperation = true;
        SetBusy(true);
        try
        {
            await Task.Run(() => LocalWorkspaceAdministration.CreatePlan(session, session.Generation, router.RouterId, kind, name));
            PlanNameInput.Clear();
            InvalidateLocalCatalogs();
            PlanWriteStatus.Text = "تم حفظ الباقة محلياً. لم تُضف إلى الراوتر. حدّث القائمة لعرضها.";
        }
        catch (Exception)
        {
            PlanWriteStatus.Text = "لم يكتمل الحفظ. تحقق من الاسم والراوتر وعدم تكرار الباقة.";
        }
        finally
        {
            localOperation = false;
            SetBusy(false);
            if (closeRequested) Close();
        }
    }

    private async void CreateLocalBatch_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || ConnectedView.Visibility != Visibility.Visible ||
            database is not ManagedDatabaseSession session ||
            PlansCatalogGrid.SelectedItem is not LocalWorkspaceCatalogRow row ||
            row.Backend == nameof(BackendKind.Pppoe)) return;
        if (MessageBox.Show("إنشاء دفعة محلية فارغة للباقة " + row.Plan + "؟ لن تُنشأ كروت ولن يُتصل بالراوتر.",
            "إنشاء دفعة محلية", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        localOperation = true;
        SetBusy(true);
        try
        {
            await Task.Run(() => LocalWorkspaceAdministration.CreateEmptyBatch(session, session.Generation,
                row.RouterId, row.BackendId, row.PlanId));
            InvalidateLocalCatalogs();
            PlanWriteStatus.Text = "تم إنشاء دفعة محلية فارغة. افتح الكروت والدفعات وحدّث القائمة.";
        }
        catch (Exception)
        {
            PlanWriteStatus.Text = "لم يكتمل إنشاء الدفعة. أعد قراءة الباقات المحلية.";
        }
        finally
        {
            localOperation = false;
            SetBusy(false);
            if (closeRequested) Close();
        }
    }

    private void InvalidateLocalCatalogs()
    {
        PlansCatalogGrid.ItemsSource = BatchesCatalogGrid.ItemsSource = null;
        PlansCatalogStatus.Text = BatchesCatalogStatus.Text = "تغيرت السجلات المحلية؛ حدّث القائمة.";
        plansPage = batchesPage = 0;
        plansHasNext = batchesHasNext = false;
        plansFilter = batchesFilter = "";
        ResetLocalInventory("تغيرت السجلات المحلية؛ حدّث الملخص.");
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void SetBusy(bool busy, bool cancellable = false)
    {
        InputPanel.IsEnabled = !busy;
        UpdatePreviewPresetActions(busy);
        LocalInventoryButton.IsEnabled = !busy && database is not null && ConnectedView.Visibility == Visibility.Visible;
        WorkspaceRefreshProfilesButton.IsEnabled = LocalInventoryButton.IsEnabled;
        PlansCatalogRefresh.IsEnabled = BatchesCatalogRefresh.IsEnabled = LocalInventoryButton.IsEnabled;
        PlansServiceFilter.IsEnabled = BatchesServiceFilter.IsEnabled = !busy;
        PlansSearch.IsEnabled = BatchesSearch.IsEnabled = !busy;
        UpdateLocalAdminActions();
        ReturnLoginButton.IsEnabled = !busy;
        SavedPanel.IsEnabled = !busy && database is not null;
        CheckButton.IsEnabled = !busy;
        RememberLoginInput.IsEnabled = !busy && database is not null;
        UpdateSavedLoginAction();
        CancelButton.Visibility = ConnectedView.Visibility == Visibility.Visible && !cancellable ? Visibility.Collapsed : Visibility.Visible;
        UpdateSavedActions(busy);
        CancelButton.IsEnabled = busy && cancellable;
    }

    private void SavedRouter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        SavedConsent.IsChecked = false;
        if (HotspotObservedCount is not null) ResetServiceObservations();
        UpdateSavedActions(IsBusy);
        ResultText.Text = "اختيار الراوتر لا يعني وجود اتصال نشط.";
    }

    // Selecting or refreshing saved options never opens a connection. Do not
    // leave a previous result visible under a newly selected ordinary router.
    private void OrdinarySavedSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateSavedActions(IsBusy);
        if (IsBusy) return;
        DiagnosticMetricsText.Text = string.Empty;
        ResultText.Text = "تغيّر اختيار راوتر API العادي. لم يُجرَ فحص للراوتر المختار.";
    }

    private void UpdateSavedActions(bool busy)
    {
        bool enabled = !busy && database is not null &&
            SavedRouterInput.SelectedItem is SavedRouterProfile { HasStoredCredentials: true };
        SavedCheckButton.IsEnabled = enabled;
        InventoryButton.IsEnabled = enabled;
        ServiceButton.IsEnabled = enabled;
        if (HotspotSessionReadButton is not null && PppoeSessionReadButton is not null)
            HotspotSessionReadButton.IsEnabled = PppoeSessionReadButton.IsEnabled = enabled && ConnectedView.Visibility == Visibility.Visible;
        if (SessionTargetInput is not null)
            SessionTargetInput.IsEnabled = !busy && database is not null && ConnectedView.Visibility == Visibility.Visible;
        if (ResourceReadButton is not null)
            ResourceReadButton.IsEnabled = enabled && ConnectedView.Visibility == Visibility.Visible;
        if (ResourceTargetInput is not null)
            ResourceTargetInput.IsEnabled = !busy && database is not null && ConnectedView.Visibility == Visibility.Visible;
        if (RouterPackagesReadButton is not null)
            RouterPackagesReadButton.IsEnabled = enabled && ConnectedView.Visibility == Visibility.Visible;
        if (WorkspacePackageTargetInput is not null)
            WorkspacePackageTargetInput.IsEnabled = !busy && database is not null && ConnectedView.Visibility == Visibility.Visible;
        if (HotspotReadButton is not null && Um6ReadButton is not null && Um7ReadButton is not null && PppoeReadButton is not null)
            HotspotReadButton.IsEnabled = Um6ReadButton.IsEnabled = Um7ReadButton.IsEnabled = PppoeReadButton.IsEnabled =
                enabled && ConnectedView.Visibility == Visibility.Visible;
        if (ServiceObservationTarget is not null)
            ServiceObservationTarget.Text = SavedRouterInput.SelectedItem is SavedRouterProfile selected
                ? "راوتر القراءة المحدد: " + selected.DisplayName + " (API-SSL)"
                : "لم يُحدد راوتر API-SSL للقراءات.";
        OrdinarySavedCheckButton.IsEnabled = !busy && database is not null &&
            OrdinarySavedList.SelectedItem is SavedRouterProfile { HasStoredCredentials: true };
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (database is not null) await RefreshProfilesAsync();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshProfilesAsync();

    private async Task LoadProfilesAsync(ManagedDatabaseSession session, Guid? select = null)
    {
        var lists = await Task.Run(() => (Tls: RouterConnectionProfiles.List(session, session.Generation),
            Ordinary: RouterConnectionProfiles.ListOrdinary(session, session.Generation)));
        var rows = lists.Tls;
        SavedLoginInput.ItemsSource = rows.Select(p => new SavedLoginChoice(p, true))
            .Concat(lists.Ordinary.Select(p => new SavedLoginChoice(p, false))).ToArray();
        SavedLoginInput.SelectedIndex = -1;
        UpdateSavedLoginAction();
        PlanRouterInput.ItemsSource = rows.Concat(lists.Ordinary).DistinctBy(x => x.RouterId).ToArray();
        PlanRouterInput.SelectedIndex = -1;
        OrdinarySavedList.ItemsSource = lists.Ordinary;
        OrdinarySavedStatus.Text = lists.Ordinary.Count == 0
            ? "لا توجد اتصالات API عادية محفوظة." : $"اتصالات API العادية المحفوظة: {lists.Ordinary.Count}";
        SavedRouterInput.ItemsSource = rows;
        SavedRouterInput.SelectedItem = select is Guid id ? rows.FirstOrDefault(x => x.RouterId == id) : null;
        SavedListStatus.Text = rows.Count == 0 ? "لا توجد راوترات محفوظة." : $"الراوترات المحفوظة: {rows.Count}";
    }

    private async Task RefreshProfilesAsync(bool preserveWorkspaceEvidence = false)
    {
        if (IsBusy || database is not ManagedDatabaseSession session) return;
        string? previousResult = preserveWorkspaceEvidence ? ResultText.Text : null;
        localOperation = true;
        SetBusy(true);
        WorkspaceProfilesRefreshStatus.Text = "جارٍ قراءة الاتصالات المحفوظة محلياً...";
        try
        {
            await LoadProfilesAsync(session);
            WorkspaceProfilesRefreshStatus.Text = "آخر قراءة محلية: " +
                DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture) +
                " — لا تثبت إمكانية الوصول إلى الراوتر.";
        }
        catch (Exception)
        {
            SavedRouterInput.ItemsSource = null;
            SavedLoginInput.ItemsSource = null;
            PlanRouterInput.ItemsSource = null;
            SavedListStatus.Text = "تعذر قراءة قائمة الراوترات المحفوظة. لم يُجرَ أي اتصال.";
            OrdinarySavedList.ItemsSource = null;
            OrdinarySavedStatus.Text = SavedListStatus.Text;
            WorkspaceProfilesRefreshStatus.Text = SavedListStatus.Text;
        }
        finally
        {
            if (previousResult is not null) ResultText.Text = previousResult;
            localOperation = false;
            SetBusy(false);
            if (closeRequested) Close();
        }
    }

    // Keep ordinary login fields separate from first-time trust and optional naming.
    private string CertificateName => string.IsNullOrWhiteSpace(CertificateNameInput.Text)
        ? HostInput.Text : CertificateNameInput.Text;

    private void TransportMode_Click(object sender, RoutedEventArgs e)
    {
        bool tls = UseTlsInput.IsChecked == true;
        if (PortInput.Text == (tls ? "8728" : "8729")) PortInput.Text = tls ? "8729" : "8728";
        SecurityExpander.IsExpanded = false;

        SecurityExpander.Visibility = tls ? Visibility.Visible : Visibility.Collapsed;

        ClearDirectPassword();
        ResultText.Text = tls ? "اختر بيانات الشهادة للاتصال المشفر." :
            "API العادي: قراءة فقط عبر شبكة محلية موثوقة أو VPN قائم. لا يتطلب شهادة.";
        SetBusy(false);
    }

    private bool TryReadEndpoint(out int port)
    {
        port = 0;
        if (string.IsNullOrWhiteSpace(HostInput.Text) || string.IsNullOrWhiteSpace(UsernameInput.Text) ||
            !int.TryParse(PortInput.Text, NumberStyles.None, CultureInfo.InvariantCulture, out port) ||
            port is < 1 or > 65535)
        {
            ResultText.Text = "أدخل عنوان الراوتر واسم المستخدم ومنفذ الاتصال الصحيح.";
            return false;
        }
        bool tls = UseTlsInput.IsChecked == true;
        if (tls && port == 8728)
        {
            ResultText.Text = "اختر منفذ API-SSL الصحيح (8729 افتراضياً) أو ألغ تحديد API-SSL لاستخدام API العادي (8728 افتراضياً).";
            return false;
        }
        if (tls && (PinInput.Text.Length != 64 || string.IsNullOrWhiteSpace(CaPathInput.Text)))
        {
            SecurityExpander.IsExpanded = true;
            ResultText.Text = "أكمل إعدادات الأمان لأول اتصال: شهادة CA وبصمة متحقق منها. اسم الشهادة اختياري إذا طابق العنوان.";
            return false;
        }
        return true;
    }

    private bool ConfirmLogin(string host, int port, bool tls) => MessageBox.Show(this,
        "اتصال بـ " + host + ":" + port.ToString(CultureInfo.InvariantCulture) +
        "؟ أكد أن الراوتر مصرح لك بفحصه ومعزول وعلى مسار موثوق." +
        (tls ? "" : "\nAPI العادي لا يشفّر الاتصال."),
        "تأكيد الاتصال", MessageBoxButton.YesNo, MessageBoxImage.Warning,
        MessageBoxResult.No) == MessageBoxResult.Yes;

    // Save only after successful supported-family authentication. Never replace
    // previously stored trust or credentials; select existing record separately.
    private async Task<string> RememberSuccessfulLoginAsync(string host, int port, bool tls, string name,
        string pin, byte[]? ca, byte[] username, byte[] password, bool vpn)
    {
        if (database is not ManagedDatabaseSession session) return " تعذر الحفظ المحلي.";
        try
        {
            Guid generation = session.Generation;
            var existing = await Task.Run(() => tls ? RouterConnectionProfiles.List(session, generation) :
                RouterConnectionProfiles.ListOrdinary(session, generation));
            if (existing.Any(p => string.Equals(p.Host, host, StringComparison.OrdinalIgnoreCase) && p.Port == port))
                return " يوجد اتصال محفوظ لهذا العنوان والمنفذ؛ لم تُستبدل بياناته.";
            string site = vpn ? "اتصالات VPN" : "اتصالات محلية";
            string router = host.Length <= 128 ? host : "راوتر محفوظ";
            if (tls && ca is not null)
                await Task.Run(() => RouterConnectionProfiles.SaveNew(session, generation, site, router,
                    host, port, name, pin, ca, username, password));
            else if (!tls)
                await Task.Run(() => RouterConnectionProfiles.SaveNewOrdinary(session, generation, site, router,
                    host, port, username, password));
            else return " لم تُحفظ بيانات الاتصال.";
        }
        catch (Exception) { return " نجح الدخول لكن تعذر تأكيد الحفظ المحلي؛ تحقق من السجلات قبل التكرار."; }
        try { await LoadProfilesAsync(session); }
        catch (Exception) { return " تم الحفظ، لكن تعذر تحديث القائمة المحلية."; }
        return " تم حفظ بيانات الدخول محلياً.";
    }

    private async void SavedLogin_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || database is not ManagedDatabaseSession session ||
            SavedLoginInput.SelectedItem is not SavedLoginChoice { Profile.HasStoredCredentials: true } choice)
            return;
        var profile = choice.Profile;
        if (!ConfirmLogin(profile.Host, profile.Port, choice.Tls)) return;
        ClearDirectPassword();
        using var cancellation = new CancellationTokenSource();
        activeCheck = cancellation;
        SetBusy(true, cancellable: true);
        ResultText.Text = "جارٍ التحقق من الاتصال المحفوظ...";
        var observation = new RouterReadObservation(CreateReadProgress(cancellation, choice.Tls));
        bool entered = false;
        try
        {
            var result = choice.Tls
                ? await RouterConnectionProfiles.CheckSavedAsync(session, session.Generation, profile.RouterId, cancellation.Token, observation)
                : await RouterConnectionProfiles.CheckSavedOrdinaryAsync(session, session.Generation, profile.RouterId,
                    profile.Host, profile.Port, cancellation.Token, observation);
            cancellation.Token.ThrowIfCancellationRequested();
            ResultText.Text = choice.Tls ? FormatResult(result) :
                "اكتمل فحص API العادي. RouterOS: " + result.Version + "؛ لم يتم التحقق من هوية الراوتر بشهادة.";
            if (result.SupportedFamily)
            {
                ShowLoginResult(profile.Host, result, choice.Tls);
                if (choice.Tls) SavedRouterInput.SelectedItem = SavedRouterInput.ItemsSource?.OfType<SavedRouterProfile>().FirstOrDefault(p => p.RouterId == profile.RouterId);
                entered = true;
            }
        }
        catch (Exception ex) { ResultText.Text = choice.Tls ? DescribeCheckError(ex) : DescribeOrdinaryApiError(ex); }
        finally
        {
            AppendReadMetrics(observation.Snapshot());
            activeCheck = null;
            SetBusy(false);
            if (closeRequested) Close();
        }
        if (entered && !closeRequested) await LoadInitialLocalDataAsync();
    }

    private async void SavedCheck_Click(object sender, RoutedEventArgs e) =>
        await RunSavedReadAsync((session, id, token, progress) => RouterConnectionProfiles.CheckSavedAsync(
            session, session.Generation, id, token, progress), FormatResult);

    private async void OrdinarySavedCheck_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || database is not ManagedDatabaseSession ||
            OrdinarySavedList.SelectedItem is not SavedRouterProfile { HasStoredCredentials: true } profile)
        {
            if (!IsBusy) ResultText.Text = "اختر راوتراً محفوظاً ببيانات اعتماد صالحة للفحص.";
            return;
        }
        if (MessageBox.Show(this,
            "فحص إصدار " + profile.DisplayName +
            " للقراءة فقط؟ أكد أن الراوتر مختبري ومعزول وعلى مسار موثوق. API العادي لا يشفّر الاتصال.",
            "تأكيد فحص API العادي", MessageBoxButton.YesNo, MessageBoxImage.Warning,
            MessageBoxResult.No) != MessageBoxResult.Yes) return;

        await RunSavedReadAsync((session, id, token, progress) => RouterConnectionProfiles.CheckSavedOrdinaryAsync(
            session, session.Generation, id, profile.Host, profile.Port, token, progress),
            result => FormatResult(result) + Environment.NewLine + "لم يتم توثيق هوية الراوتر بشهادة.", profile);
    }

    private async void ResourceRead_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || ConnectedView.Visibility != Visibility.Visible || database is null ||
            SavedRouterInput.SelectedItem is not SavedRouterProfile { HasStoredCredentials: true } profile) return;
        if (!ConfirmLogin(profile.Host, profile.Port, true)) return;
        SavedConsent.IsChecked = true;
        ResetResourceObservation();
        ResourceStatusText.Text = "جارٍ قراءة أداء الراوتر...";
        await RunSavedReadAsync((session, id, token, progress) => RouterConnectionProfiles.ReadSavedResourcesAsync(
            session, session.Generation, id, token, progress), result => "RouterOS: " + result.Version +
                " — انتهى فحص الأداء؛ التفاصيل في المراقبة.",
            completed: (result, selected) => ShowResourceObservation(result, selected, DateTimeOffset.UtcNow),
            failed: () => { ResetResourceObservation(); ResourceStatusText.Text = "لم تكتمل قراءة الأداء؛ القياسات غير معروفة."; });
    }

    internal void ResetResourceObservation()
    {
        if (ResourceCpuText is null) return;
        ResourceCpuText.Text = "المعالج: غير مقاس";
        ResourceMemoryText.Text = "الذاكرة: غير مقاسة";
        ResourceUptimeText.Text = "مدة التشغيل: غير مقاسة";
        ResourceStatusText.Text = "لم يُقرأ أداء الراوتر بعد.";
        ResourceCpuBar.Value = ResourceMemoryBar.Value = 0;
        ResourceCpuBar.Visibility = ResourceMemoryBar.Visibility = Visibility.Collapsed;
    }

    internal void ShowResourceObservation(RouterOsResourceObservation result, SavedRouterProfile profile, DateTimeOffset observedAt)
    {
        if (ConnectedView.Visibility != Visibility.Visible) return;
        ResetResourceObservation();
        ResourceStatusText.Text = profile.DisplayName + " — " + result.Version + " — " +
            observedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);
        if (result.Family is not (RouterOsFamily.V6 or RouterOsFamily.V7) ||
            result.CpuPercent is not int cpu || cpu is < 0 or > 100 ||
            result.TotalMemoryBytes is not ulong total || total == 0 ||
            result.UsedMemoryBytes is not ulong used || string.IsNullOrWhiteSpace(result.Uptime))
        {
            ResourceStatusText.Text += Environment.NewLine + "القياسات غير متاحة أو العائلة غير مدعومة.";
            return;
        }
        double memoryPercent = (double)used / total * 100;
        ResourceCpuText.Text = "المعالج: " + cpu.ToString(CultureInfo.InvariantCulture) + "%";
        ResourceMemoryText.Text = "الذاكرة المستخدمة: " +
            ((decimal)used / 1048576m).ToString("0.##", CultureInfo.InvariantCulture) + " / " +
            ((decimal)total / 1048576m).ToString("0.##", CultureInfo.InvariantCulture) + " MiB (" +
            memoryPercent.ToString("0.#", CultureInfo.InvariantCulture) + "%)";
        ResourceUptimeText.Text = "مدة التشغيل: " + result.Uptime;
        ResourceCpuBar.Value = cpu;
        ResourceMemoryBar.Value = memoryPercent;
        ResourceCpuBar.Visibility = ResourceMemoryBar.Visibility = Visibility.Visible;
    }

    private void WorkspacePackagesPage_Click(object sender, RoutedEventArgs e)
    {
        if (!IsBusy && ConnectedView.Visibility == Visibility.Visible)
            WorkspaceTabs.SelectedItem = WorkspaceServicesTab;
    }

    private async void WorkspacePackagesRead_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || ConnectedView.Visibility != Visibility.Visible || database is null ||
            SavedRouterInput.SelectedItem is not SavedRouterProfile { HasStoredCredentials: true } profile) return;
        if (!ConfirmLogin(profile.Host, profile.Port, true)) return;
        SavedConsent.IsChecked = true;
        await ReadPackagesObservationAsync();
    }

    private async void Inventory_Click(object sender, RoutedEventArgs e)
    {
        if (SavedConsent.IsChecked != true) { ResultText.Text = "أكد صلاحية الفحص للراوتر المختار."; return; }
        await ReadPackagesObservationAsync();
    }

    private async Task ReadPackagesObservationAsync()
    {
        if (IsBusy || ConnectedView.Visibility != Visibility.Visible || database is null ||
            SavedConsent.IsChecked != true || SavedRouterInput.SelectedItem is not SavedRouterProfile { HasStoredCredentials: true }) return;
        ResetPackagesObservation();
        RouterPackagesStatus.Text = "جارٍ قراءة الحزم من الراوتر المحدد...";
        await RunSavedReadAsync((session, id, token, progress) => RouterConnectionProfiles.DiscoverSavedAsync(
            session, session.Generation, id, token, progress), FormatInventory,
            completed: (result, profile) => ShowPackagesObservation(result, profile, DateTimeOffset.UtcNow),
            failed: () => { ResetPackagesObservation(); RouterPackagesStatus.Text = "لم تكتمل قراءة الحزم؛ الحالة غير معروفة."; });
    }

    private sealed record PackageDisplayRow(string Name, string Version, string State, string Scheduled);

    internal void ResetPackagesObservation()
    {
        if (RouterPackagesGrid is null) return;
        RouterPackagesGrid.ItemsSource = null;
        RouterPackagesVersion.Text = "إصدار الحزم: غير مقروء";
        RouterPackagesUmState.Text = "User Manager: غير مقروء";
        RouterPackagesStatus.Text = "لم تُقرأ الحزم بعد.";
    }

    internal void ShowPackagesObservation(RouterOsInventory result, SavedRouterProfile profile, DateTimeOffset observedAt)
    {
        if (ConnectedView.Visibility != Visibility.Visible) return;
        ResetPackagesObservation();
        RouterPackagesVersion.Text = "RouterOS: " + result.Version;
        RouterPackagesStatus.Text = profile.DisplayName + " — " +
            observedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);
        if (result.Family == RouterOsFamily.Unsupported)
        {
            RouterPackagesStatus.Text += Environment.NewLine + "عائلة غير مدعومة؛ لم تُقرأ الحزم.";
            return;
        }
        RouterPackagesUmState.Text = result.UserManagerPackage switch
        {
            UserManagerPackageState.InstalledEnabled => "User Manager: حزمة متطابقة ومفعلة حسب القراءة.",
            UserManagerPackageState.DisabledOrAvailable => "User Manager: الحزمة معطلة أو متاحة فقط حسب القراءة.",
            UserManagerPackageState.NotListed => "User Manager: لم تظهر الحزمة في القراءة.",
            _ => "User Manager: حالة الحزمة غير مؤكدة."
        };
        RouterPackagesGrid.ItemsSource = result.Packages.Select(p => new PackageDisplayRow(
            p.Name, p.Version ?? "—", p.Disabled switch { true => "معطلة", false => "غير معطلة", _ => "غير معروف" },
            string.IsNullOrEmpty(p.Scheduled) ? "—" : p.Scheduled)).ToArray();
        RouterPackagesStatus.Text += Environment.NewLine + "الحزم المرئية: " + result.Packages.Count.ToString(CultureInfo.InvariantCulture);
    }

    private (TextBlock Count, TextBlock Status) ServiceObservationControls(BackendKind kind) => kind switch
    {
        BackendKind.Hotspot => (HotspotObservedCount, HotspotObservedStatus),
        BackendKind.UserManager6 => (Um6ObservedCount, Um6ObservedStatus),
        BackendKind.UserManager7 => (Um7ObservedCount, Um7ObservedStatus),
        BackendKind.Pppoe => (PppoeObservedCount, PppoeObservedStatus),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private (TextBlock Count, TextBlock Status, string Label) SessionCountControls(BackendKind backend) => backend switch
    {
        BackendKind.Hotspot => (HotspotSessionCountText, HotspotSessionStatus, "Hotspot"),
        BackendKind.Pppoe => (PppoeSessionCountText, PppoeSessionStatus, "PPPoE"),
        _ => throw new ArgumentOutOfRangeException(nameof(backend))
    };

    internal void ResetSessionCounts()
    {
        if (HotspotSessionCountText is null || PppoeSessionCountText is null) return;
        foreach (var backend in new[] { BackendKind.Hotspot, BackendKind.Pppoe })
        {
            var (count, status, label) = SessionCountControls(backend);
            count.Text = label + ": —";
            status.Text = "لم تُقرأ الجلسات بعد.";
        }
    }

    internal void ShowSessionCount(RouterOsSessionCount observation, SavedRouterProfile profile, DateTimeOffset observedAt)
    {
        if (ConnectedView.Visibility != Visibility.Visible) return;
        var (count, status, label) = SessionCountControls(observation.Backend);
        count.Text = label + ": " + (observation.ConfirmedCount?.ToString(CultureInfo.InvariantCulture) ?? "—");
        string state = observation.ConfirmedCount is not null ? "اكتملت قراءة عدد الجلسات." :
            observation.State switch
            {
                RouterOsServiceProbeState.NotApplicable => "عائلة غير مدعومة.",
                RouterOsServiceProbeState.Rejected => "رُفضت قراءة الجلسات.",
                RouterOsServiceProbeState.ConnectionTerminated => "انقطع اتصال القراءة.",
                _ => "العدد غير مؤكد."
            };
        status.Text = profile.DisplayName + " — " + observedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture) +
            Environment.NewLine + state;
    }

    private async void SessionCountRead_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || ConnectedView.Visibility != Visibility.Visible || database is null ||
            SavedRouterInput.SelectedItem is not SavedRouterProfile { HasStoredCredentials: true } profile ||
            sender is not Button { Tag: string tag }) return;
        BackendKind? kind = tag switch { "hotspot" => BackendKind.Hotspot, "pppoe" => BackendKind.Pppoe, _ => null };
        if (kind is not BackendKind backend || !ConfirmLogin(profile.Host, profile.Port, true)) return;
        SavedConsent.IsChecked = true;
        var (count, status, label) = SessionCountControls(backend);
        count.Text = label + ": —";
        status.Text = "جارٍ قراءة عدد الجلسات...";
        await RunSavedReadAsync((session, id, token, progress) => RouterConnectionProfiles.ReadSavedSessionCountAsync(
            session, session.Generation, id, backend, token, progress), result => "انتهت محاولة قراءة عدد الجلسات؛ التفاصيل في صفحة الجلسات.",
            completed: (result, selected) => ShowSessionCount(result, selected, DateTimeOffset.UtcNow),
            failed: () => { count.Text = label + ": —"; status.Text = "لم تكتمل القراءة؛ العدد غير معروف."; });
    }

    internal void ResetServiceObservations()
    {
        ResetPackagesObservation();
        ResetResourceObservation();
        ResetSessionCounts();
        foreach (var kind in new[] { BackendKind.Hotspot, BackendKind.UserManager6, BackendKind.UserManager7, BackendKind.Pppoe })
        {
            var (count, status) = ServiceObservationControls(kind);
            count.Text = "—";
            status.Text = "لم تُقرأ الخدمة بعد.";
        }
    }

    internal void ShowServiceObservation(RouterOsServiceProbe result, SavedRouterProfile profile, DateTimeOffset observedAt)
    {
        if (ConnectedView.Visibility != Visibility.Visible) return;
        var (count, status) = ServiceObservationControls(result.Backend);
        count.Text = result.State == RouterOsServiceProbeState.Readable && result.AccountCount is long value && value >= 0
            ? value.ToString(CultureInfo.InvariantCulture) : "—";
        status.Text = profile.DisplayName + " — " + observedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture)
            + Environment.NewLine + FormatService(result);
    }

    private async void WorkspaceServiceRead_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || ConnectedView.Visibility != Visibility.Visible || database is null ||
            SavedRouterInput.SelectedItem is not SavedRouterProfile { HasStoredCredentials: true } profile ||
            sender is not Button { Tag: string tag }) return;
        BackendKind? kind = tag switch
        {
            "0" => BackendKind.Hotspot, "1" => BackendKind.UserManager6,
            "2" => BackendKind.UserManager7, "3" => BackendKind.Pppoe, _ => null
        };
        if (kind is not BackendKind backend || !ConfirmLogin(profile.Host, profile.Port, true)) return;
        SavedConsent.IsChecked = true;
        await ReadServiceObservationAsync(backend);
    }

    private async Task ReadServiceObservationAsync(BackendKind kind)
    {
        if (IsBusy || ConnectedView.Visibility != Visibility.Visible || database is null ||
            SavedConsent.IsChecked != true || SavedRouterInput.SelectedItem is not SavedRouterProfile { HasStoredCredentials: true }) return;
        var (count, status) = ServiceObservationControls(kind);
        count.Text = "—";
        status.Text = "جارٍ قراءة العدد من الراوتر المحدد...";
        await RunSavedReadAsync((session, id, token, progress) => RouterConnectionProfiles.ProbeSavedServiceAsync(
            session, session.Generation, id, kind, token, progress), FormatService,
            completed: (result, profile) => ShowServiceObservation(result, profile, DateTimeOffset.UtcNow),
            failed: () => { count.Text = "—"; status.Text = "لم تكتمل قراءة الخدمة؛ العدد غير معروف."; });
    }

    private async void Service_Click(object sender, RoutedEventArgs e)
    {
        BackendKind? backend = ServiceInput.SelectedIndex switch
        {
            0 => BackendKind.Hotspot,
            1 => BackendKind.UserManager6,
            2 => BackendKind.UserManager7,
            3 => BackendKind.Pppoe,
            _ => null
        };
        if (backend is not BackendKind kind) return;
        if (SavedConsent.IsChecked != true) { ResultText.Text = "أكد صلاحية الفحص للراوتر المختار."; return; }
        await ReadServiceObservationAsync(kind);
    }

    private async Task RunSavedReadAsync<T>(
        Func<ManagedDatabaseSession, Guid, CancellationToken, IProgress<RouterReadPhase>, Task<T>> read,
        Func<T, string> format, SavedRouterProfile? confirmedOrdinary = null,
        Action<T, SavedRouterProfile>? completed = null, Action? failed = null)
    {
        if (IsBusy || database is not ManagedDatabaseSession session) return;
        bool ordinary = confirmedOrdinary is not null;
        var profile = confirmedOrdinary ?? SavedRouterInput.SelectedItem as SavedRouterProfile;
        ResultText.Text = "لم يُنفذ فحص صالح بعد.";
        if ((!ordinary && SavedConsent.IsChecked != true) ||
            profile is not { HasStoredCredentials: true })
        {
            ResultText.Text = "اختر راوتراً محفوظاً وأكد صلاحية فحصه في المختبر المعزول.";
            return;
        }
        using var cancellation = new CancellationTokenSource();
        activeCheck = cancellation;
        SetBusy(true, cancellable: true);
        ClearDirectPassword();
        ResultText.Text = "جارٍ فحص الراوتر المختار...";
        var observation = new RouterReadObservation(CreateReadProgress(cancellation, tls: !ordinary));
        try
        {
            var result = await Task.Run(() => read(session, profile.RouterId, cancellation.Token, observation),
                cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            ResultText.Text = profile.DisplayName + Environment.NewLine + format(result);
            completed?.Invoke(result, profile);
        }
        catch (Exception ex)
        {
            failed?.Invoke();
            ResultText.Text = ordinary ? DescribeOrdinaryApiError(ex) : DescribeCheckError(ex);
        }
        finally
        {
            AppendReadMetrics(observation.Snapshot());
            SavedConsent.IsChecked = false;
            activeCheck = null;
            SetBusy(false);
            if (closeRequested) Close();
        }
    }

    private void AppendReadMetrics(RouterReadMetrics metrics)
    {
        DiagnosticMetricsText.Text = $"زمن الفحص حتى النتيجة: {metrics.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture)} ms" +
            Environment.NewLine +
            $"مراحل القراءة بعد المصادقة: {metrics.AuthenticatedReadingPhases.ToString(CultureInfo.InvariantCulture)}" +
            Environment.NewLine +
            $"إشارات إعادة الاتصال: {metrics.ReconnectSignals.ToString(CultureInfo.InvariantCulture)}" +
            Environment.NewLine + "هذه قياسات للفحص الحالي فقط؛ لا تثبت اتصالاً نشطاً أو اكتمال التأهيل الميداني.";
    }

    // Progress<T> captures the WPF dispatcher. Ignore late callbacks after cancellation,
    // completion, or the start of another operation so stale status cannot overwrite a result.
    private IProgress<RouterReadPhase> CreateReadProgress(CancellationTokenSource operation, bool tls = true) =>
        new Progress<RouterReadPhase>(phase =>
        {
            if (!ReferenceEquals(activeCheck, operation) || operation.IsCancellationRequested) return;
            ResultText.Text = phase switch
            {
                RouterReadPhase.Connecting => tls ? "جارٍ فتح اتصال آمن والتحقق من هوية الراوتر..." : "جارٍ الاتصال عبر API العادي...",
                RouterReadPhase.Reading => tls ? "جارٍ قراءة البيانات عبر الاتصال الموثق..." : "تم قبول تسجيل الدخول؛ جارٍ قراءة إصدار الراوتر...",
                RouterReadPhase.Reconnecting => "انقطعت القراءة. جارٍ إعادة الاتصال مرة واحدة والتحقق من الهوية مجدداً...",
                _ => "جارٍ الفحص..."
            };
        });

    private static string FormatInventory(RouterOsInventory result)
    {
        var text = new StringBuilder();
        text.AppendLine($"RouterOS: {result.Version}");
        if (result.Family == RouterOsFamily.Unsupported)
            return text.Append("عائلة غير مدعومة؛ لم تُقرأ الحزم أو تُفحص الخدمات.").ToString();
        text.AppendLine(result.UserManagerPackage switch
        {
            UserManagerPackageState.InstalledEnabled => "User Manager: حزمة متطابقة ومفعلة حسب القراءة.",
            UserManagerPackageState.DisabledOrAvailable => "User Manager: الحزمة معطلة أو متاحة فقط حسب القراءة.",
            UserManagerPackageState.NotListed => "User Manager: لم تظهر الحزمة في نتيجة القراءة.",
            _ => "User Manager: حالة الحزمة غير مؤكدة."
        });
        text.AppendLine("الحزم المرئية:");
        if (result.Packages.Count == 0) text.AppendLine("لم تظهر حزم في القراءة المكتملة.");
        foreach (var package in result.Packages)
        {
            string state = package.Disabled switch { true => "معطلة", false => "غير معطلة", _ => "غير معروف" };
            text.AppendLine($"{package.Name} | {package.Version ?? "—"} | {state}" +
                (string.IsNullOrEmpty(package.Scheduled) ? "" : $" | مجدولة: {package.Scheduled}"));
        }
        return text.Append("قراءة الحزم لا تثبت تشغيل الخدمة أو الترخيص أو صلاحية الإدارة. أُغلق اتصال الفحص.").ToString();
    }

    private static string FormatService(RouterOsServiceProbe result)
    {
        string service = result.Backend switch
        {
            BackendKind.Hotspot => "Hotspot",
            BackendKind.UserManager6 => "User Manager v6",
            BackendKind.UserManager7 => "User Manager v7",
            BackendKind.Pppoe => "PPPoE",
            _ => "غير معروف"
        };
        string state = result.State switch
        {
            RouterOsServiceProbeState.Readable when result.AccountCount is long count =>
                $"أُجيزت قراءة العدد. الحسابات المرئية: {count.ToString(CultureInfo.InvariantCulture)}.",
            RouterOsServiceProbeState.NotApplicable => "الخدمة لا تنطبق على عائلة RouterOS المقروءة؛ لم يُرسل أمر الخدمة.",
            RouterOsServiceProbeState.Rejected => "رفض الراوتر قراءة الخدمة؛ لا يمكن تأكيد توفرها أو صلاحياتها.",
            RouterOsServiceProbeState.ConnectionTerminated => "أنهى الراوتر جلسة القراءة؛ النتيجة غير مؤكدة.",
            _ => "حالة القراءة غير مؤكدة."
        };
        return $"{service} — {result.Family}: {state}" + Environment.NewLine +
            "لا يثبت عدد الحسابات تشغيل الخدمة أو صلاحية الكتابة. أُغلق اتصال الفحص.";
    }

    private static string FormatResult(RouterConnectionResult result) => result.SupportedFamily
        ? $"نجح الفحص الآمن. إصدار RouterOS: {result.Version}. أُغلق اتصال الفحص؛ لا يعني ذلك التأهيل الميداني النهائي."
        : $"اكتملت القراءة. إصدار RouterOS: {result.Version}. هذه العائلة خارج نطاق الدعم المحدد.";

    private static string DescribeCheckError(Exception error) => error switch
    {
        OperationCanceledException => "أُلغي الفحص. لم يتم اعتماد نتيجة اتصال.",
        TimeoutException => "انتهت مهلة الفحص. تحقق من المسار والمنفذ.",
        AuthenticationException => "تعذر التحقق من الشهادة أو البصمة أو تسجيل الدخول. لم يُقبل الاتصال.",
        CryptographicException => "تعذر استخدام بيانات الاعتماد أو الشهادة. تحقق من إعدادات Windows والثقة.",
        ArgumentException => "بيانات الاتصال أو شهادة CA أو البصمة غير صالحة.",
        UnauthorizedAccessException => "تعذر الوصول إلى الملف أو البيانات المحلية.",
        SocketException => "تعذر الوصول إلى الراوتر عبر مسار الشبكة.",
        InvalidDataException => "رد الراوتر أو البيانات المحلية غير صالح. لم يتم اعتماد نتيجة.",
        EndOfStreamException => "انقطع الاتصال قبل اكتمال القراءة. لم يتم اعتماد بيانات جزئية؛ يمكنك الفحص مجدداً.",
        IOException => "تعذر إكمال القراءة. لم يتم اعتماد نتيجة.",
        InvalidOperationException => "تعذر إكمال الفحص الآمن، أو يوجد فحص آخر.",
        _ => "حدث خطأ غير متوقع. لم يتم اعتماد نتيجة اتصال."
    };

    private static string DescribeOrdinaryApiError(Exception error) =>
        RouterLocalApiCheck.ClassifyFailure(error) switch
        {
            RouterLocalApiFailure.Cancelled => "أُلغي الفحص. لم يتم اعتماد نتيجة اتصال.",
            RouterLocalApiFailure.Timeout => "انتهت مهلة فحص API. تحقق من المسار والمنفذ واستجابة الراوتر.",
            RouterLocalApiFailure.InvalidInput => "أدخل عنوان IPv4 خاصاً صحيحاً ومنفذاً صالحاً وبيانات الدخول.",
            RouterLocalApiFailure.AuthenticationRejected => "رفض الراوتر تسجيل الدخول عبر API. تحقق من اسم المستخدم وكلمة المرور وصلاحية api لمجموعة الحساب. لا يلزم API-SSL للاتصال العادي.",
            RouterLocalApiFailure.ConnectionRefused => "رُفض الاتصال بالمنفذ. تحقق من تشغيل خدمة API والمنفذ المخصص لها وقواعد السماح.",
            RouterLocalApiFailure.Unreachable => "تعذر الوصول إلى الراوتر. تحقق من الشبكة المحلية أو اتصال VPN ومسار العنوان.",
            RouterLocalApiFailure.Interrupted => "انقطع الاتصال قبل اكتمال القراءة. لم يتم اعتماد بيانات جزئية؛ يمكنك الفحص مجدداً.",
            RouterLocalApiFailure.InvalidReply => "رد الراوتر غير صالح أو رُفض أمر القراءة. تحقق من إصدار RouterOS وصلاحية القراءة.",
            RouterLocalApiFailure.BusyOrInvalidState => "تعذر بدء الفحص أو يوجد فحص آخر. حاول بعد انتهاء العملية الحالية.",
            _ => "تعذر إكمال فحص API العادي. لم يتم اعتماد نتيجة اتصال."
        };

    private void ChooseCa_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "DER certificate (*.der;*.cer)|*.der;*.cer|All files (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) == true) CaPathInput.Text = dialog.FileName;
    }

    private async void Check_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy) return;
        DiagnosticMetricsText.Text = string.Empty;
        ResultText.Text = "لم يُنفذ فحص صالح بعد.";
        if (!TryReadEndpoint(out int port))
        {
            ClearDirectPassword();
            return;
        }

        bool tls = UseTlsInput.IsChecked == true;
        string host = HostInput.Text;
        if (!ConfirmLogin(host, port, tls)) { ClearDirectPassword(); return; }
        bool remember = RememberLoginInput.IsChecked == true;
        bool vpn = VpnRouteInput.IsChecked == true;
        bool entered = false;
        byte[]? ca = null;
        string name = CertificateName;
        string pin = PinInput.Text;
        string path = CaPathInput.Text;
        byte[] username = Encoding.UTF8.GetBytes(UsernameInput.Text);
        byte[] password = [];
        using var cancellation = new CancellationTokenSource();
        activeCheck = cancellation;
        SetBusy(true, cancellable: true);
        ResultText.Text = tls ? "جارٍ التحقق من الاتصال الآمن..." : "جارٍ فحص API العادي...";
        var observation = new RouterReadObservation(CreateReadProgress(cancellation, tls));
        try
        {
            using (SecureString secret = PasswordInput.SecurePassword)
                password = EncodeSecret(secret);
            ClearDirectPassword();
            RouterConnectionResult result;
            if (tls)
            {
                ca = await Task.Run(() => ReadCaAsync(path, cancellation.Token), cancellation.Token);
                result = await RouterConnectionCheck.CheckAsync(host, port, name, pin, ca,
                    username, password, cancellation.Token, observation);
            }
            else
                result = await RouterLocalApiCheck.CheckAsync(host, port, username, password,
                    cancellation.Token, observation);
            cancellation.Token.ThrowIfCancellationRequested();
            ResultText.Text = tls ? FormatResult(result) :
                $"اكتمل فحص API العادي. RouterOS: {result.Version}. " +
                (result.SupportedFamily ? "عائلة مدعومة. " : "عائلة غير مدعومة. ") +
                "أُغلق اتصال القراءة؛ لم يتم التحقق من هوية الراوتر بشهادة.";
            if (result.SupportedFamily)
            {
                // The authenticated read is complete. Local persistence is atomic and
                // no longer cancellable mid-commit; closing still waits for cleanup.
                CancelButton.IsEnabled = false;
                string saved = remember ? await RememberSuccessfulLoginAsync(host, port, tls, name, pin, ca, username, password, vpn) : "";
                if (closeRequested) return;
                ShowLoginResult(host, result, tls);
                entered = true;
                ResultText.Text = (tls ? "تم قبول الدخول والتحقق من الشهادة." : "تم قبول الدخول عبر API العادي؛ لا توجد جلسة نشطة الآن.") + saved;
            }
        }
        catch (Exception ex)
        {
            ResultText.Text = tls ? DescribeCheckError(ex) : DescribeOrdinaryApiError(ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(username);
            CryptographicOperations.ZeroMemory(password);
            ClearDirectPassword();

            AppendReadMetrics(observation.Snapshot());
            activeCheck = null;
            SetBusy(false);
            if (closeRequested) Close();
        }
        if (entered && !closeRequested) await LoadInitialLocalDataAsync();
    }

    private async Task LoadInitialLocalDataAsync()
    {
        if (IsBusy || ConnectedView.Visibility != Visibility.Visible || database is not ManagedDatabaseSession session) return;
        localOperation = true;
        SetBusy(true);
        ResetLocalInventory("جارٍ قراءة الملخص المحلي...");
        try
        {
            var snapshot = await Task.Run(() => LocalWorkspaceInventory.Read(session, session.Generation));
            ShowLocalInventory(snapshot);
        }
        catch (Exception) { ResetLocalInventory("تعذرت قراءة الملخص المحلي. الأعداد غير معروفة."); }
        finally
        {
            localOperation = false;
            SetBusy(false);
            if (closeRequested) Close();
        }
        // These are separate bounded local reads, not a snapshot of live router data.
        if (closeRequested || ConnectedView.Visibility != Visibility.Visible || IsBusy) return;
        await LoadWorkspaceCatalogAsync(session, false, 0, "");
        if (closeRequested || ConnectedView.Visibility != Visibility.Visible || IsBusy) return;
        await LoadWorkspaceCatalogAsync(session, true, 0, "");
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        CancelButton.IsEnabled = false;
        activeCheck?.Cancel();
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!IsBusy) return;
        e.Cancel = true;
        closeRequested = true;
        CancelButton.IsEnabled = false;
        activeCheck?.Cancel();
    }

    // The authentication encoder avoids immutable plaintext copies; the optional
    // explicit reveal control is a separate UI path. Clear both temporary buffers.
    private static byte[] EncodeSecret(SecureString secret)
    {
        char[] chars = new char[secret.Length];
        IntPtr buffer = Marshal.SecureStringToGlobalAllocUnicode(secret);
        try
        {
            Marshal.Copy(buffer, chars, 0, chars.Length);
            return Encoding.UTF8.GetBytes(chars);
        }
        finally
        {
            Array.Clear(chars);
            Marshal.ZeroFreeGlobalAllocUnicode(buffer);
        }
    }

    private static async Task<byte[]> ReadCaAsync(string path, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 4096, useAsync: true);
        if (stream.Length is < 1 or > 65536)
            throw new InvalidDataException("Invalid CA file length.");
        byte[] data = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(data, token);
        if (await stream.ReadAsync(new byte[1], token) != 0)
            throw new InvalidDataException("CA file length changed.");
        return data;
    }
}
