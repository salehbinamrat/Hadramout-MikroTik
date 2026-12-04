using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;
using Hadramout.Infrastructure;

namespace Hadramout.Desktop;

public partial class MainWindow : Window
{
    private CancellationTokenSource? activeCheck;
    private bool closeRequested;
    private bool localOperation;
    private readonly ManagedDatabaseSession? database;

    public MainWindow() => InitializeComponent();

    internal MainWindow(ManagedDatabaseSession session) : this()
    {
        database = session ?? throw new ArgumentNullException(nameof(session));
        SavedPanel.IsEnabled = true;
        SaveButton.IsEnabled = true;
    }

    private bool IsBusy => activeCheck is not null || localOperation;

    private void SetBusy(bool busy, bool cancellable = false)
    {
        InputPanel.IsEnabled = !busy;
        SavedPanel.IsEnabled = !busy && database is not null;
        CheckButton.IsEnabled = !busy;
        SaveButton.IsEnabled = !busy && database is not null;
        SavedCheckButton.IsEnabled = !busy &&
            SavedRouterInput.SelectedItem is SavedRouterProfile { HasStoredCredentials: true };
        CancelButton.IsEnabled = busy && cancellable;
    }

    private void SavedRouter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        SavedConsent.IsChecked = false;
        SavedCheckButton.IsEnabled = !IsBusy &&
            SavedRouterInput.SelectedItem is SavedRouterProfile { HasStoredCredentials: true };
        ResultText.Text = "اختيار الراوتر لا يعني وجود اتصال نشط.";
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (database is not null) await RefreshProfilesAsync();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshProfilesAsync();

    private async Task LoadProfilesAsync(ManagedDatabaseSession session, Guid? select = null)
    {
        var rows = await Task.Run(() => RouterConnectionProfiles.List(session, session.Generation));
        SavedRouterInput.ItemsSource = rows;
        SavedRouterInput.SelectedItem = select is Guid id ? rows.FirstOrDefault(x => x.RouterId == id) : null;
        SavedListStatus.Text = rows.Count == 0 ? "لا توجد راوترات محفوظة." : $"الراوترات المحفوظة: {rows.Count}";
    }

    private async Task RefreshProfilesAsync()
    {
        if (IsBusy || database is not ManagedDatabaseSession session) return;
        localOperation = true;
        SetBusy(true);
        try { await LoadProfilesAsync(session); }
        catch (Exception)
        {
            SavedRouterInput.ItemsSource = null;
            SavedListStatus.Text = "تعذر قراءة قائمة الراوترات المحفوظة. لم يُجرَ أي اتصال.";
        }
        finally
        {
            localOperation = false;
            SetBusy(false);
            if (closeRequested) Close();
        }
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || database is not ManagedDatabaseSession session) return;
        ResultText.Text = "لم تُحفظ بيانات جديدة.";
        if (LabConsent.IsChecked != true ||
            !int.TryParse(PortInput.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int port) ||
            port is < 1 or > 65535 || string.IsNullOrWhiteSpace(HostInput.Text) ||
            string.IsNullOrWhiteSpace(CertificateNameInput.Text) || PinInput.Text.Length != 64 ||
            string.IsNullOrWhiteSpace(UsernameInput.Text) || string.IsNullOrWhiteSpace(CaPathInput.Text) ||
            string.IsNullOrWhiteSpace(SiteInput.Text) || string.IsNullOrWhiteSpace(RouterNameInput.Text))
        {
            PasswordInput.Clear();
            ResultText.Text = "أكمل بيانات الموقع والراوتر والاعتماد والشهادة وأكد عزل المختبر.";
            return;
        }
        if (MessageBox.Show(this,
            "حفظ بيانات هذا الراوتر الجديد محلياً وتشفير بيانات الاعتماد لحساب Windows الحالي؟ الحفظ لا يتصل بالراوتر ولا يستبدل سجلاً قائماً.",
            "تأكيد الحفظ المحلي", MessageBoxButton.YesNo, MessageBoxImage.Question,
            MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            PasswordInput.Clear();
            LabConsent.IsChecked = false;
            return;
        }
        string site = SiteInput.Text, router = RouterNameInput.Text, host = HostInput.Text;
        string name = CertificateNameInput.Text, pin = PinInput.Text, path = CaPathInput.Text;
        byte[] username = Encoding.UTF8.GetBytes(UsernameInput.Text), password = [];
        localOperation = true;
        SetBusy(true);
        bool committed = false;
        try
        {
            using (SecureString secret = PasswordInput.SecurePassword)
                password = EncodeSecret(secret);
            PasswordInput.Clear();
            byte[] ca = await Task.Run(() => ReadCaAsync(path, CancellationToken.None));
            Guid id = await Task.Run(() => RouterConnectionProfiles.SaveNew(session, session.Generation,
                site, router, host, port, name, pin, ca, username, password));
            committed = true;
            CryptographicOperations.ZeroMemory(username);
            CryptographicOperations.ZeroMemory(password);
            await LoadProfilesAsync(session, id);
            ResultText.Text = "تم الحفظ المحلي المشفر. لم يحدث أي اتصال بالراوتر؛ اختر فحصه بشكل مستقل.";
        }
        catch (Exception ex)
        {
            if (committed)
            {
                SavedRouterInput.ItemsSource = null;
                SavedListStatus.Text = "تم الحفظ ولكن تعذر تحديث القائمة. استخدم تحديث القائمة.";
                ResultText.Text = "تم الحفظ بالفعل. لا تكرر التسجيل؛ حدث القائمة.";
            }
            else ResultText.Text = ex is SqliteException { SqliteErrorCode: 19 }
                ? "رُفض الحفظ بسبب تعارض البيانات أو قيد سلامة. لم يُستبدل أي راوتر."
                : "تعذر حفظ البيانات المحلية بأمان. لم يتم تأكيد الحفظ.";
        }
        finally
        {
            CryptographicOperations.ZeroMemory(username);
            CryptographicOperations.ZeroMemory(password);
            PasswordInput.Clear();
            LabConsent.IsChecked = false;
            localOperation = false;
            SetBusy(false);
            if (closeRequested) Close();
        }
    }

    private async void SavedCheck_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || database is not ManagedDatabaseSession session) return;
        ResultText.Text = "لم يُنفذ فحص صالح بعد.";
        if (SavedConsent.IsChecked != true ||
            SavedRouterInput.SelectedItem is not SavedRouterProfile { HasStoredCredentials: true } profile)
        {
            ResultText.Text = "اختر راوتراً محفوظاً وأكد صلاحية فحصه في المختبر المعزول.";
            return;
        }
        using var cancellation = new CancellationTokenSource();
        activeCheck = cancellation;
        SetBusy(true, cancellable: true);
        PasswordInput.Clear();
        ResultText.Text = "جارٍ فحص الراوتر المختار...";
        try
        {
            var result = await Task.Run(() => RouterConnectionProfiles.CheckSavedAsync(session,
                session.Generation, profile.RouterId, cancellation.Token), cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            ResultText.Text = FormatResult(result);
        }
        catch (Exception ex) { ResultText.Text = DescribeCheckError(ex); }
        finally
        {
            SavedConsent.IsChecked = false;
            activeCheck = null;
            SetBusy(false);
            if (closeRequested) Close();
        }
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
        IOException => "تعذر إكمال القراءة. لم يتم اعتماد نتيجة.",
        InvalidOperationException => "تعذر إكمال الفحص الآمن، أو يوجد فحص آخر.",
        _ => "حدث خطأ غير متوقع. لم يتم اعتماد نتيجة اتصال."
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
        ResultText.Text = "لم يُنفذ فحص صالح بعد.";
        if (LabConsent.IsChecked != true ||
            !int.TryParse(PortInput.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int port) ||
            port is < 1 or > 65535 || string.IsNullOrWhiteSpace(HostInput.Text) ||
            string.IsNullOrWhiteSpace(CertificateNameInput.Text) || PinInput.Text.Length != 64 ||
            string.IsNullOrWhiteSpace(UsernameInput.Text) || string.IsNullOrWhiteSpace(CaPathInput.Text))
        {
            PasswordInput.Clear();
            ResultText.Text = "أكمل الحقول وتحقق من المنفذ والبصمة وأكد عزل بيئة الاختبار.";
            return;
        }

        string host = HostInput.Text;
        string name = CertificateNameInput.Text;
        string pin = PinInput.Text;
        string path = CaPathInput.Text;
        byte[] username = Encoding.UTF8.GetBytes(UsernameInput.Text);
        byte[] password = [];
        using var cancellation = new CancellationTokenSource();
        activeCheck = cancellation;
        SetBusy(true, cancellable: true);
        ResultText.Text = "جارٍ التحقق من الاتصال الآمن...";
        try
        {
            using (SecureString secret = PasswordInput.SecurePassword)
                password = EncodeSecret(secret);
            PasswordInput.Clear();
            byte[] ca = await Task.Run(() => ReadCaAsync(path, cancellation.Token), cancellation.Token);
            var result = await RouterConnectionCheck.CheckAsync(host, port, name, pin, ca,
                username, password, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            ResultText.Text = FormatResult(result);
        }
        catch (Exception ex) { ResultText.Text = DescribeCheckError(ex); }
        finally
        {
            CryptographicOperations.ZeroMemory(username);
            CryptographicOperations.ZeroMemory(password);
            PasswordInput.Clear();
            LabConsent.IsChecked = false;
            activeCheck = null;
            SetBusy(false);
            if (closeRequested) Close();
        }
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

    // No immutable plaintext password string; clear both temporary buffers.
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
