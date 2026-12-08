using Hadramout.Core;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class SecureVoucherGeneratorTests
{
    [Theory]
    [InlineData(VoucherAlphabet.Digits, 6)]
    [InlineData(VoucherAlphabet.Digits, 64)]
    [InlineData(VoucherAlphabet.UppercaseAlphanumeric, 8)]
    [InlineData(VoucherAlphabet.MixedCaseAlphanumeric, 12)]
    public void UsernameOnlyIsExplicitAndHasNoPassword(VoucherAlphabet alphabet, int length)
    {
        using var value = SecureVoucherGenerator.Generate(new(VoucherLoginMode.UsernameOnly, alphabet, length));
        Assert.Equal(VoucherLoginMode.UsernameOnly, value.Mode);
        Assert.Equal(length, value.Username.Length);
        Assert.True(value.Username.All(c => InAlphabet(c, alphabet)));
        Assert.True(value.Password.IsEmpty);
    }

    [Theory]
    [InlineData(VoucherAlphabet.Digits, 6)]
    [InlineData(VoucherAlphabet.UppercaseAlphanumeric, 12)]
    [InlineData(VoucherAlphabet.MixedCaseAlphanumeric, 64)]
    public void IdenticalModeCopiesExactUsernameToOwnedPassword(VoucherAlphabet alphabet, int length)
    {
        using var value = SecureVoucherGenerator.Generate(new(VoucherLoginMode.Identical, alphabet, length));
        Assert.Equal(VoucherLoginMode.Identical, value.Mode);
        Assert.Equal(length, value.Password.Length);
        Assert.True(value.Username.All(c => InAlphabet(c, alphabet)));
        Assert.True(System.Text.Encoding.ASCII.GetBytes(value.Username).AsSpan().SequenceEqual(value.Password.Span));
    }

    [Theory]
    [InlineData(VoucherAlphabet.Digits, 6, VoucherAlphabet.Digits, 6)]
    [InlineData(VoucherAlphabet.MixedCaseAlphanumeric, 8, VoucherAlphabet.UppercaseAlphanumeric, 16)]
    [InlineData(VoucherAlphabet.UppercaseAlphanumeric, 64, VoucherAlphabet.MixedCaseAlphanumeric, 64)]
    public void DifferentModeHasSeparateValidNonidenticalPassword(VoucherAlphabet userAlphabet,
        int userLength, VoucherAlphabet passwordAlphabet, int passwordLength)
    {
        using var value = SecureVoucherGenerator.Generate(new(VoucherLoginMode.Different,
            userAlphabet, userLength, passwordAlphabet, passwordLength));
        Assert.Equal(VoucherLoginMode.Different, value.Mode);
        Assert.Equal(userLength, value.Username.Length);
        Assert.Equal(passwordLength, value.Password.Length);
        Assert.True(value.Username.All(c => InAlphabet(c, userAlphabet)));
        Assert.True(value.Password.ToArray().All(b => InAlphabet((char)b, passwordAlphabet)));
        Assert.False(System.Text.Encoding.ASCII.GetBytes(value.Username).AsSpan().SequenceEqual(value.Password.Span));
    }

    [Theory]
    [InlineData("bad-mode")]
    [InlineData("bad-alphabet")]
    [InlineData("short-user")]
    [InlineData("long-user")]
    [InlineData("missing-password-length")]
    [InlineData("missing-password-alphabet")]
    [InlineData("short-password")]
    [InlineData("long-password")]
    [InlineData("bad-password-alphabet")]
    [InlineData("username-only-extra")]
    [InlineData("identical-extra")]
    public void RejectsInvalidOrAmbiguousOptions(string scenario)
    {
        var options = new VoucherGenerationOptions(VoucherLoginMode.Different,
            VoucherAlphabet.Digits, 8, VoucherAlphabet.Digits, 8);
        options = scenario switch
        {
            "bad-mode" => options with { Mode = (VoucherLoginMode)99 },
            "bad-alphabet" => options with { UsernameAlphabet = (VoucherAlphabet)99 },
            "short-user" => options with { UsernameLength = 5 },
            "long-user" => options with { UsernameLength = 65 },
            "missing-password-length" => options with { PasswordLength = null },
            "missing-password-alphabet" => options with { PasswordAlphabet = null },
            "short-password" => options with { PasswordLength = 5 },
            "long-password" => options with { PasswordLength = 65 },
            "bad-password-alphabet" => options with { PasswordAlphabet = (VoucherAlphabet)99 },
            "username-only-extra" => options with { Mode = VoucherLoginMode.UsernameOnly },
            "identical-extra" => options with { Mode = VoucherLoginMode.Identical },
            _ => throw new ArgumentException(nameof(scenario))
        };
        Assert.ThrowsAny<ArgumentException>(() => SecureVoucherGenerator.Generate(options));
    }

    [Theory]
    [InlineData(VoucherLoginMode.Identical)]
    [InlineData(VoucherLoginMode.Different)]
    public void DisposalWipesOwnedPasswordAndRejectsFurtherAccess(VoucherLoginMode mode)
    {
        var options = mode == VoucherLoginMode.Different
            ? new VoucherGenerationOptions(mode, VoucherAlphabet.Digits, 8, VoucherAlphabet.Digits, 8)
            : new VoucherGenerationOptions(mode, VoucherAlphabet.Digits, 8);
        using var value = SecureVoucherGenerator.Generate(options);
        var memory = value.Password;
        Assert.True(memory.ToArray().All(b => b != 0));
        value.Dispose();
        Assert.True(memory.ToArray().All(b => b == 0));
        Assert.Throws<ObjectDisposedException>(() => { _ = value.Password; });
        value.Dispose();
    }

    private static bool InAlphabet(char c, VoucherAlphabet alphabet) => alphabet switch
    {
        VoucherAlphabet.Digits => c is >= '0' and <= '9',
        VoucherAlphabet.UppercaseAlphanumeric => c is >= '0' and <= '9' or >= 'A' and <= 'Z',
        VoucherAlphabet.MixedCaseAlphanumeric => c is >= '0' and <= '9' or >= 'A' and <= 'Z' or >= 'a' and <= 'z',
        _ => false
    };
}
