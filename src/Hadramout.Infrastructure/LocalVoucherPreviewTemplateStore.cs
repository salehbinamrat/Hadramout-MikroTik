using System.Buffers.Binary;
using System.Security.Cryptography;
using Hadramout.Core;

namespace Hadramout.Infrastructure;

public enum VoucherPreviewTemplateLoadState { Missing, Invalid, Loaded }

public sealed record VoucherPreviewTemplateLoadResult(
    VoucherPreviewTemplateLoadState State, VoucherPreviewTemplate? Template);

// Raw premultiplied BGRA pixels only; no original image metadata or path.
public sealed record VoucherPreviewArtworkPixels(int Width, int Height, byte[] Pixels)
{
    public const int MaxDimension = 2048;
    public const int MaxPixelBytes = MaxDimension * MaxDimension * 4;

    public bool IsValid => Width is > 0 and <= MaxDimension && Height is > 0 and <= MaxDimension &&
        Pixels is not null && Pixels.Length == Width * Height * 4;
}

public sealed record VoucherPreviewDesignLoadResult(VoucherPreviewTemplateLoadState State,
    VoucherPreviewTemplate? Template, VoucherPreviewArtworkPixels? Artwork);

// Single local preview preset. The host supplies its trusted, per-user data directory,
// never a path from a template, a router, or a voucher. No database or printer access.
public sealed class LocalVoucherPreviewTemplateStore
{
    internal const string FileName = "voucher-preview-template.json";
    // V3 envelope: magic, geometry length, width, height, geometry JSON, raw pixels, SHA-256.
    private static ReadOnlySpan<byte> ArtworkMagic => "HVP3"u8;
    private const int HeaderLength = 16;
    private const int DigestLength = 32;
    internal const int MaxDesignBytes = HeaderLength + VoucherPreviewTemplateFormat.MaxEncodedBytes +
        VoucherPreviewArtworkPixels.MaxPixelBytes + DigestLength;

    private readonly string directory;
    private readonly string destination;

    public const int MaxAdditionalSlots = 8;

    public LocalVoucherPreviewTemplateStore(string trustedDataDirectory, int slot = 0)
    {
        if (slot is < 0 or > MaxAdditionalSlots) throw new ArgumentOutOfRangeException(nameof(slot));
        ArgumentException.ThrowIfNullOrWhiteSpace(trustedDataDirectory);
        directory = Path.GetFullPath(trustedDataDirectory);
        destination = Path.Combine(directory, slot == 0 ? FileName :
            "voucher-preview-template-" + slot.ToString("D2", System.Globalization.CultureInfo.InvariantCulture) + ".json");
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

    public VoucherPreviewDesignLoadResult LoadDesign()
    {
        FileStream source;
        try { source = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
        catch (FileNotFoundException) { return new(VoucherPreviewTemplateLoadState.Missing, null, null); }
        catch (DirectoryNotFoundException) { return new(VoucherPreviewTemplateLoadState.Missing, null, null); }
        using (source)
        {
            long length = source.Length;
            if (length is <= 0 or > MaxDesignBytes)
                return new(VoucherPreviewTemplateLoadState.Invalid, null, null);
            byte[] bytes = new byte[(int)length];
            if (source.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false) != bytes.Length || source.ReadByte() != -1)
                return new(VoucherPreviewTemplateLoadState.Invalid, null, null);
            return DecodeDesign(bytes);
        }
    }

    private static VoucherPreviewDesignLoadResult DecodeDesign(byte[] bytes)
    {
        var invalid = new VoucherPreviewDesignLoadResult(VoucherPreviewTemplateLoadState.Invalid, null, null);
        if (!bytes.AsSpan().StartsWith(ArtworkMagic))
            return VoucherPreviewTemplateFormat.TryDeserialize(bytes, out var legacy)
                ? new(VoucherPreviewTemplateLoadState.Loaded, legacy, null) : invalid;
        if (bytes.Length < HeaderLength + DigestLength) return invalid;
        int geometryLength = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4, 4));
        int width = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8, 4));
        int height = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(12, 4));
        if (geometryLength is <= 0 or > VoucherPreviewTemplateFormat.MaxEncodedBytes ||
            width is <= 0 or > VoucherPreviewArtworkPixels.MaxDimension ||
            height is <= 0 or > VoucherPreviewArtworkPixels.MaxDimension)
            return invalid;
        int pixelLength = width * height * 4;
        if (bytes.Length != HeaderLength + geometryLength + pixelLength + DigestLength ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes.AsSpan(0, bytes.Length - DigestLength)),
                bytes.AsSpan(bytes.Length - DigestLength)) ||
            !VoucherPreviewTemplateFormat.TryDeserialize(bytes.AsMemory(HeaderLength, geometryLength), out var template))
            return invalid;
        return new(VoucherPreviewTemplateLoadState.Loaded, template,
            new VoucherPreviewArtworkPixels(width, height, bytes.AsSpan(HeaderLength + geometryLength, pixelLength).ToArray()));
    }

    public void SaveDesign(VoucherPreviewTemplate template, VoucherPreviewArtworkPixels? artwork)
    {
        if (artwork is null) { Save(template); return; }
        if (!artwork.IsValid) throw new ArgumentException("Invalid preview artwork pixels.", nameof(artwork));
        byte[] geometry = VoucherPreviewTemplateFormat.Serialize(template);
        if (geometry.Length > VoucherPreviewTemplateFormat.MaxEncodedBytes)
            throw new ArgumentException("Preview geometry exceeds size limit.", nameof(template));
        var bytes = new byte[HeaderLength + geometry.Length + artwork.Pixels.Length + DigestLength];
        ArtworkMagic.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4, 4), geometry.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8, 4), artwork.Width);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(12, 4), artwork.Height);
        geometry.CopyTo(bytes, HeaderLength);
        artwork.Pixels.CopyTo(bytes, HeaderLength + geometry.Length);
        SHA256.HashData(bytes.AsSpan(0, bytes.Length - DigestLength)).CopyTo(bytes, bytes.Length - DigestLength);
        Publish(bytes);
    }

    public void Save(VoucherPreviewTemplate template) => Publish(VoucherPreviewTemplateFormat.Serialize(template));

    private void Publish(byte[] bytes)
    {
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
