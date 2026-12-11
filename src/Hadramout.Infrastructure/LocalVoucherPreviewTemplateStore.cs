using Hadramout.Core;

namespace Hadramout.Infrastructure;

public enum VoucherPreviewTemplateLoadState { Missing, Invalid, Loaded }

public sealed record VoucherPreviewTemplateLoadResult(
    VoucherPreviewTemplateLoadState State, VoucherPreviewTemplate? Template);

// Single local preview preset. The host supplies its trusted, per-user data directory,
// never a path from a template, a router, or a voucher. No database or printer access.
public sealed class LocalVoucherPreviewTemplateStore
{
    internal const string FileName = "voucher-preview-template.json";
    private readonly string directory;
    private readonly string destination;

    public LocalVoucherPreviewTemplateStore(string trustedDataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(trustedDataDirectory);
        directory = Path.GetFullPath(trustedDataDirectory);
        destination = Path.Combine(directory, FileName);
    }

    public VoucherPreviewTemplateLoadResult Load()
    {
        FileStream source;
        try
        {
            source = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }
        catch (FileNotFoundException) { return new(VoucherPreviewTemplateLoadState.Missing, null); }
        catch (DirectoryNotFoundException) { return new(VoucherPreviewTemplateLoadState.Missing, null); }

        using (source)
        {
            // Include one extra byte to detect oversized input without reading it all.
            var bytes = new byte[VoucherPreviewTemplateFormat.MaxEncodedBytes + 1];
            int length = source.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            if (VoucherPreviewTemplateFormat.TryDeserialize(bytes.AsMemory(0, length), out var template))
                return new(VoucherPreviewTemplateLoadState.Loaded, template);
            return new(VoucherPreviewTemplateLoadState.Invalid, null);
        }
    }

    public void Save(VoucherPreviewTemplate template)
    {
        byte[] bytes = VoucherPreviewTemplateFormat.Serialize(template);
        Directory.CreateDirectory(directory);
        string staged = Path.Combine(directory, $".{FileName}.{Guid.NewGuid():N}.tmp");
        bool ownsStage = false;
        try
        {
            using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsStage = true;
                output.Write(bytes);
                output.Flush(flushToDisk: true);
            }
            // Publish the complete staged file by a same-directory move. No power-loss guarantee is inferred.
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
