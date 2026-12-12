using Hadramout.Core;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class VoucherSamplePresentationTests
{
    [Theory]
    [InlineData(VoucherLoginMode.UsernameOnly, "مستخدم", null)]
    [InlineData(VoucherLoginMode.Identical, "رمز موحّد", null)]
    [InlineData(VoucherLoginMode.Different, "مستخدم", "مرور")]
    public void DisplaysOnlyNonCredentialLabelsForSelectedMode(VoucherLoginMode mode, string user, string? password)
    {
        var sample = VoucherSamplePresentation.ForMode(mode);
        Assert.Equal(user, sample.UserLabel);
        Assert.Equal(password, sample.PasswordLabel);
    }

    [Fact]
    public void UndefinedModeIsRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => VoucherSamplePresentation.ForMode((VoucherLoginMode)int.MaxValue));
    }
}
