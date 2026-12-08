using System.Security.Cryptography;
using System.Text;

namespace Hadramout.Core;

public enum VoucherLoginMode { UsernameOnly = 1, Identical = 2, Different = 3 }
public enum VoucherAlphabet { Digits = 1, UppercaseAlphanumeric = 2, MixedCaseAlphanumeric = 3 }

public sealed record VoucherGenerationOptions(VoucherLoginMode Mode,
    VoucherAlphabet UsernameAlphabet, int UsernameLength,
    VoucherAlphabet? PasswordAlphabet = null, int? PasswordLength = null);

// Local transient candidate, not a reservation or proof of remote uniqueness.
// The caller owns this lease, must not log the username or password, and must
// dispose it after handing the password to the existing protected storage path.
// Disposal wipes owned password bytes, not the immutable username string or
// copies that a caller may have made. Do not concurrently dispose and consume.
public sealed class GeneratedVoucher : IDisposable
{
    private byte[]? password;

    internal GeneratedVoucher(VoucherLoginMode mode, string username, byte[] password)
    {
        Mode = mode;
        Username = username;
        this.password = password;
    }

    public VoucherLoginMode Mode { get; }
    public string Username { get; }
    public ReadOnlyMemory<byte> Password =>
        password ?? throw new ObjectDisposedException(nameof(GeneratedVoucher));

    public void Dispose()
    {
        var owned = Interlocked.Exchange(ref password, null);
        if (owned is not null)
            CryptographicOperations.ZeroMemory(owned);
    }
}

public static class SecureVoucherGenerator
{
    public const int MinimumLength = 6;
    public const int MaximumLength = 64;
    private const int MaximumDistinctAttempts = 32;

    // GetInt32 uses rejection sampling; never use modulo-reduced random bytes,
    // timestamps, counters, GUID substrings or a noncryptographic PRNG.
    public static GeneratedVoucher Generate(VoucherGenerationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!Enum.IsDefined(options.Mode))
            throw new ArgumentException("Explicit supported voucher mode required.", nameof(options));
        string userAlphabet = Alphabet(options.UsernameAlphabet);
        ValidateLength(options.UsernameLength);
        string? passwordAlphabet = null;
        if (options.Mode == VoucherLoginMode.Different)
        {
            if (options.PasswordAlphabet is not VoucherAlphabet alphabet ||
                options.PasswordLength is not int length)
                throw new ArgumentException("Different mode requires explicit password options.", nameof(options));
            passwordAlphabet = Alphabet(alphabet);
            ValidateLength(length);
        }
        else if (options.PasswordAlphabet.HasValue || options.PasswordLength.HasValue)
            throw new ArgumentException("Separate password options apply only to different mode.", nameof(options));

        byte[] userBytes = new byte[options.UsernameLength];
        byte[]? ownedPassword = null;
        try
        {
            Fill(userBytes, userAlphabet);
            switch (options.Mode)
            {
                case VoucherLoginMode.UsernameOnly:
                    ownedPassword = [];
                    break;
                case VoucherLoginMode.Identical:
                    ownedPassword = userBytes.ToArray();
                    break;
                case VoucherLoginMode.Different:
                    ownedPassword = new byte[options.PasswordLength!.Value];
                    bool distinct = false;
                    for (int i = 0; i < MaximumDistinctAttempts; i++)
                    {
                        Fill(ownedPassword, passwordAlphabet!);
                        if (!ownedPassword.AsSpan().SequenceEqual(userBytes))
                        {
                            distinct = true;
                            break;
                        }
                    }
                    if (!distinct)
                        throw new CryptographicException("Unable to generate distinct voucher credentials.");
                    break;
            }
            var result = new GeneratedVoucher(options.Mode, Encoding.ASCII.GetString(userBytes), ownedPassword!);
            ownedPassword = null; // transfer ownership only on success
            return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(userBytes);
            if (ownedPassword is not null)
                CryptographicOperations.ZeroMemory(ownedPassword);
        }
    }

    private static void Fill(Span<byte> destination, string alphabet)
    {
        for (int i = 0; i < destination.Length; i++)
            destination[i] = (byte)alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
    }

    private static void ValidateLength(int length)
    {
        if (length is < MinimumLength or > MaximumLength)
            throw new ArgumentOutOfRangeException(nameof(length), "Unsupported voucher candidate length.");
    }

    private static string Alphabet(VoucherAlphabet alphabet) => alphabet switch
    {
        VoucherAlphabet.Digits => "0123456789",
        VoucherAlphabet.UppercaseAlphanumeric => "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ",
        VoucherAlphabet.MixedCaseAlphanumeric => "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz",
        _ => throw new ArgumentOutOfRangeException(nameof(alphabet))
    };
}
