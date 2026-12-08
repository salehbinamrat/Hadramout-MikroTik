using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Hadramout.Infrastructure;

// Fixed vocabulary only. Never include paths, exception messages, DB contents or credentials.
public enum ManagedStartupStage
{
    KnownFolder, LocalVolume, PrivateDirectory, SessionLock, ActivePointer,
    InitialWorkspace, InitialDatabase, PublishInitialGeneration, PublishInitialPointer,
    ExistingGeneration, OpenAndUpgrade
}

public static class ManagedStartupDiagnostic
{
    public static bool IsExpected(Exception error) => error is IOException or UnauthorizedAccessException
        or InvalidDataException or InvalidOperationException or SqliteException or NotSupportedException
        or ArgumentException or System.Security.SecurityException;

    public static bool IsSessionSharingViolation(ManagedStartupStage stage, Exception error) =>
        stage == ManagedStartupStage.SessionLock && error is IOException &&
        error.HResult == unchecked((int)0x80070020);

    public static string Describe(ManagedStartupStage stage, Exception error)
    {
        string advice = stage switch
        {
            ManagedStartupStage.KnownFolder or ManagedStartupStage.LocalVolume =>
                "تعذر الوصول إلى مجلد بيانات Windows المحلي على قرص ثابت. تحقق من حساب Windows ومسار LocalAppData.",
            ManagedStartupStage.PrivateDirectory or ManagedStartupStage.InitialWorkspace =>
                "تعذر إنشاء مجلد البيانات الخاص أو التحقق من صلاحياته. لا تغيّر الصلاحيات أو تنقل البيانات عشوائياً.",
            ManagedStartupStage.SessionLock when IsSessionSharingViolation(stage, error) =>
                "ملف جلسة قاعدة البيانات قيد الاستخدام. أغلق النسخة الأخرى من حضرموت مايكروتيك، أو تحقق من إدارة المهام إذا بقيت عملية سابقة. لا تحذف ملف القفل أو قاعدة البيانات.",
            ManagedStartupStage.SessionLock =>
                "تعذر حجز جلسة قاعدة البيانات. أغلق جميع نسخ البرنامج من حساب Windows نفسه وتحقق من صلاحيات المجلد.",
            ManagedStartupStage.ActivePointer or ManagedStartupStage.ExistingGeneration =>
                "تعذر التحقق من مؤشر قاعدة البيانات أو الجيل النشط. لا تحذف أي ملف؛ يلزم تشخيص الاستعادة.",
            ManagedStartupStage.InitialDatabase =>
                "تعذر إنشاء قاعدة البيانات الأولية أو التحقق منها. يلزم فحص رمز SQLite وتوافق Windows.",
            ManagedStartupStage.PublishInitialGeneration or ManagedStartupStage.PublishInitialPointer =>
                "تعذر إتمام نشر قاعدة البيانات الأولية. احتفظ بالملفات الموجودة؛ يلزم تشخيص قبل إعادة الإنشاء.",
            ManagedStartupStage.OpenAndUpgrade =>
                "تعذر فتح قاعدة البيانات أو تحديث بنيتها أو التحقق منها. احتفظ بالملفات الموجودة.",
            _ => "تعذر فتح قاعدة البيانات بأمان."
        };
        string sqlite = error is SqliteException e
            ? $" | SQLite={e.SqliteErrorCode.ToString(CultureInfo.InvariantCulture)}/{e.SqliteExtendedErrorCode.ToString(CultureInfo.InvariantCulture)}"
            : "";
        // HResult and fixed type name are enough to distinguish common errors without raw exception text.
        return advice + Environment.NewLine +
            "لم يتم استبدال قاعدة البيانات. اضغط Ctrl+C لنسخ تفاصيل الرسالة وأرسلها للدعم." +
            Environment.NewLine + $"HMK-START/{stage} | {error.GetType().Name} | HRESULT=0x{error.HResult:X8}" + sqlite +
            Environment.NewLine + $"Windows={Environment.OSVersion.Version} | .NET={Environment.Version} | {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}";
    }
}
