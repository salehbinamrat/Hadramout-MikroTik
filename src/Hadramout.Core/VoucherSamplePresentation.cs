namespace Hadramout.Core;

// Deliberately non-credential labels. Preview never creates a usable card.
public readonly record struct VoucherSamplePresentation(string UserLabel, string? PasswordLabel)
{
    public static VoucherSamplePresentation ForMode(VoucherLoginMode mode) => mode switch
    {
        VoucherLoginMode.UsernameOnly => new("مستخدم", null),
        VoucherLoginMode.Identical => new("رمز موحّد", null),
        VoucherLoginMode.Different => new("مستخدم", "مرور"),
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };
}
