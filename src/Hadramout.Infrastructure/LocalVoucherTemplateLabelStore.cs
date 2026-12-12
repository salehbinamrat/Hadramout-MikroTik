using System.Globalization;
using System.Text;

namespace Hadramout.Infrastructure;

public enum VoucherTemplateLabelState { Missing, Invalid, Loaded }
public sealed record VoucherTemplateLabelResult(VoucherTemplateLabelState State, string? Name);

// A display label only. Never a path, credential, router identity, or template key.
// Each fixed slot retains its existing geometry and artwork independently.
public sealed class LocalVoucherTemplateLabelStore
{
    public const int MaxSlot = 8;
    public const int MaxNameLength = 64;
    private const int MaxEncodedBytes = 256;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly string directory;

    public LocalVoucherTemplateLabelStore(string trustedDataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(trustedDataDirectory);
        directory = Path.GetFullPath(trustedDataDirectory);
    }

    public static bool TryNormalize(string? value, out string? name)
    {
        name = null;
        if (value is null || value.Length > MaxNameLength * 2) return false;
        string normalized;
        try { normalized = value.Trim(' ').Normalize(NormalizationForm.FormC); }
        catch (ArgumentException) { return false; }
        if (normalized.Length is 0 or > MaxNameLength || !normalized.Any(char.IsLetterOrDigit))
            return false;
        foreach (char c in normalized)
        {
            // Arabic combining marks are accepted; controls, bidi overrides,
            // separators, paths and supplementary code points are not.
            if (char.IsLetterOrDigit(c) || char.GetUnicodeCategory(c) is
                UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark ||
                c is ' ' or '-' or '_') continue;
            return false;
        }
        name = normalized;
        return true;
    }

    private string SlotPath(int slot)
    {
        if (slot is < 0 or > MaxSlot) throw new ArgumentOutOfRangeException(nameof(slot));
        return Path.Combine(directory, "voucher-preview-label-" + slot.ToString("D2", CultureInfo.InvariantCulture) + ".txt");
    }

    public VoucherTemplateLabelResult Load(int slot)
    {
        string path = SlotPath(slot);
        FileStream input;
        try { input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
        catch (FileNotFoundException) { return new(VoucherTemplateLabelState.Missing, null); }
        catch (DirectoryNotFoundException) { return new(VoucherTemplateLabelState.Missing, null); }
        using (input)
        {
            var buffer = new byte[MaxEncodedBytes + 1];
            int read = input.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            if (read == 0 || read > MaxEncodedBytes) return new(VoucherTemplateLabelState.Invalid, null);
            try
            {
                string raw = Utf8.GetString(buffer, 0, read);
                if (TryNormalize(raw, out var name) && string.Equals(raw, name, StringComparison.Ordinal))
                    return new(VoucherTemplateLabelState.Loaded, name);
            }
            catch (DecoderFallbackException) { }
            return new(VoucherTemplateLabelState.Invalid, null);
        }
    }

    public void Save(int slot, string name)
    {
        string destination = SlotPath(slot);
        if (!TryNormalize(name, out var normalized))
            throw new ArgumentException("Invalid voucher template display name.", nameof(name));
        byte[] bytes = Utf8.GetBytes(normalized!);
        if (bytes.Length > MaxEncodedBytes) throw new ArgumentException("Label exceeds byte limit.", nameof(name));
        Directory.CreateDirectory(directory);
        string staged = Path.Combine(directory, $".voucher-preview-label-{Guid.NewGuid():N}.tmp");
        bool ownsStage = false;
        try
        {
            using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsStage = true;
                output.Write(bytes);
                output.Flush(flushToDisk: true);
            }
            File.Move(staged, destination, overwrite: true);
            ownsStage = false;
        }
        finally
        {
            if (ownsStage)
            {
                try { File.Delete(staged); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
