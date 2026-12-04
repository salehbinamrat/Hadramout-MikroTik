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
using Microsoft.Win32;
using Hadramout.Infrastructure;

namespace Hadramout.Desktop;

public partial class MainWindow : Window
{
    private CancellationTokenSource? activeCheck;
    private bool closeRequested;

    public MainWindow() => InitializeComponent();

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
        if (activeCheck is not null) return;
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
        InputPanel.IsEnabled = false;
        CheckButton.IsEnabled = false;
        CancelButton.IsEnabled = true;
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
            ResultText.Text = result.SupportedFamily
                ? $"نجح الفحص الآمن. إصدار RouterOS: {result.Version}. أُغلق اتصال الفحص؛ لا يعني ذلك التأهيل الميداني النهائي."
                : $"اكتملت القراءة. إصدار RouterOS: {result.Version}. هذه العائلة خارج نطاق الدعم المحدد.";
        }
        catch (OperationCanceledException)
        { ResultText.Text = "أُلغي الفحص. لم يتم اعتماد نتيجة اتصال."; }
        catch (TimeoutException)
        { ResultText.Text = "انتهت مهلة الفحص. تحقق من المسار والمنفذ."; }
        catch (AuthenticationException)
        { ResultText.Text = "تعذر التحقق من الشهادة أو البصمة أو تسجيل الدخول. لم يُقبل الاتصال."; }
        catch (CryptographicException)
        { ResultText.Text = "تعذر قراءة شهادة CA صحيحة. تحقق من صيغة DER."; }
        catch (ArgumentException)
        { ResultText.Text = "بيانات الاتصال أو شهادة CA أو البصمة غير صالحة."; }
        catch (UnauthorizedAccessException)
        { ResultText.Text = "تعذر الوصول إلى ملف الشهادة."; }
        catch (SocketException)
        { ResultText.Text = "تعذر الوصول إلى الراوتر عبر مسار الشبكة."; }
        catch (InvalidDataException)
        { ResultText.Text = "رد الراوتر أو ملف الشهادة غير صالح. لم يتم اعتماد نتيجة."; }
        catch (IOException)
        { ResultText.Text = "تعذر إكمال القراءة أو فتح ملف الشهادة. لم يتم اعتماد نتيجة."; }
        catch (InvalidOperationException)
        { ResultText.Text = "تعذر إكمال الفحص الآمن، أو يوجد فحص آخر للعنوان نفسه."; }
        catch (Exception)
        { ResultText.Text = "حدث خطأ غير متوقع. لم يتم اعتماد نتيجة اتصال."; }
        finally
        {
            CryptographicOperations.ZeroMemory(username);
            CryptographicOperations.ZeroMemory(password);
            PasswordInput.Clear();
            LabConsent.IsChecked = false;
            activeCheck = null;
            InputPanel.IsEnabled = true;
            CheckButton.IsEnabled = true;
            CancelButton.IsEnabled = false;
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
        if (activeCheck is null) return;
        e.Cancel = true;
        closeRequested = true;
        CancelButton.IsEnabled = false;
        activeCheck.Cancel();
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
