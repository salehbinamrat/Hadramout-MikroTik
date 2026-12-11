using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Windows.Media.Imaging;

namespace Hadramout.Desktop;

// Local, transient artwork. Bound compressed input and PNG dimensions before decoding.
// No URL resolution, metadata display, persistent source path, or template migration.
internal static class PreviewArtwork
{
    internal const int MaxBytes = 4 * 1024 * 1024;
    internal const int MaxDimension = 2048;

    internal static BitmapSource Load(string path)
    {
        string fullPath = Path.GetFullPath(path);
        string? root = Path.GetPathRoot(fullPath);
        if (!Path.IsPathFullyQualified(path) || root is null || root.Length != 3 ||
            !char.IsAsciiLetter(root[0]) || root[1] != ':' || root[2] != '\\' ||
            fullPath.AsSpan(2).Contains(':') ||
            !string.Equals(Path.GetExtension(fullPath), ".png", StringComparison.OrdinalIgnoreCase) ||
            new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new InvalidDataException("Only local PNG files are supported.");

        string[] components = fullPath[root.Length..].Split('\\');
        if (components.Any(p => p.Length == 0 || p.EndsWith('.') || p.EndsWith(' ')))
            throw new InvalidDataException("Invalid artwork path.");

        byte[] bytes;
        var directories = new List<SafeFileHandle>();
        try
        {
            // Inspect each component without following it, and hold its handle without
            // write/delete sharing until the selected file has been read.
            string current = root;
            directories.Add(OpenLocalComponent(current, directory: true));
            for (int index = 0; index < components.Length - 1; index++)
            {
                current = Path.Combine(current, components[index]);
                directories.Add(OpenLocalComponent(current, directory: true));
            }

            using var file = OpenLocalComponent(Path.Combine(current, components[^1]), directory: false);
            using var stream = new FileStream(file, FileAccess.Read);
            long length = stream.Length;
            if (length is <= 0 or > MaxBytes)
                throw new InvalidDataException("Artwork file size exceeds bounds.");
            bytes = new byte[(int)length];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1)
                throw new InvalidDataException("Artwork file changed during read.");
        }
        finally
        {
            for (int index = directories.Count - 1; index >= 0; index--)
                directories[index].Dispose();
        }
        return Decode(bytes);
    }

    private static SafeFileHandle OpenLocalComponent(string path, bool directory)
    {
        const uint ReadAttributes = 0x80, GenericRead = 0x80000000, ShareRead = 1, OpenExisting = 3;
        const uint OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000;
        const uint DirectoryAttribute = 0x10, ReparsePointAttribute = 0x400, OfflineAttribute = 0x1000;
        const int FileAttributeTagInfo = 9;
        var handle = CreateFile(path, directory ? ReadAttributes : GenericRead,
            ShareRead, IntPtr.Zero, OpenExisting, OpenReparsePoint | (directory ? BackupSemantics : 0), IntPtr.Zero);
        if (!handle.IsInvalid &&
            GetFileInformationByHandleEx(handle, FileAttributeTagInfo, out var information, 8) != 0 &&
            (information.Attributes & (ReparsePointAttribute | OfflineAttribute)) == 0 &&
            ((information.Attributes & DirectoryAttribute) != 0) == directory)
            return handle;

        handle.Dispose();
        throw new InvalidDataException("Only ordinary local files and directories are supported.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTagInformation
    {
        public uint Attributes;
        public uint ReparseTag;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass,
        out AttributeTagInformation information, uint size);

    internal static BitmapSource Decode(byte[] bytes)
    {
        ReadOnlySpan<byte> data = bytes;
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (data.Length < 33 || data.Length > MaxBytes || !data[..8].SequenceEqual(signature) ||
            BinaryPrimitives.ReadUInt32BigEndian(data[8..12]) != 13 ||
            !data[12..16].SequenceEqual("IHDR"u8))
            throw new InvalidDataException("Invalid PNG header.");
        uint width = BinaryPrimitives.ReadUInt32BigEndian(data[16..20]);
        uint height = BinaryPrimitives.ReadUInt32BigEndian(data[20..24]);
        if (width == 0 || height == 0 || width > MaxDimension || height > MaxDimension)
            throw new InvalidDataException("Artwork dimensions exceed bounds.");

        // Reject malformed/truncated chunk structure and animated PNG before WIC decode.
        int offset = 8;
        bool hasData = false, ended = false;
        while (offset <= data.Length - 12)
        {
            uint length = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
            if (length > (uint)(data.Length - offset - 12))
                throw new InvalidDataException("Truncated PNG chunk.");
            var type = data.Slice(offset + 4, 4);
            uint expectedCrc = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset + 8 + (int)length, 4));
            if (ComputeCrc(data.Slice(offset + 4, 4 + (int)length)) != expectedCrc)
                throw new InvalidDataException("Invalid PNG chunk checksum.");
            if (type.SequenceEqual("acTL"u8) || type.SequenceEqual("fcTL"u8) || type.SequenceEqual("fdAT"u8))
                throw new InvalidDataException("Animated artwork is unsupported.");
            if (offset != 8 && type.SequenceEqual("IHDR"u8))
                throw new InvalidDataException("Duplicate PNG header.");
            if (type.SequenceEqual("IDAT"u8)) hasData = true;
            offset += 12 + (int)length;
            if (type.SequenceEqual("IEND"u8))
            {
                ended = length == 0 && offset == data.Length;
                break;
            }
        }
        if (!hasData || !ended)
            throw new InvalidDataException("Incomplete PNG artwork.");

        using var input = new MemoryStream(bytes, writable: false);
        var decoder = new PngBitmapDecoder(input, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile,
            BitmapCacheOption.OnLoad);
        if (decoder.Frames.Count != 1 || decoder.Frames[0].PixelWidth != (int)width ||
            decoder.Frames[0].PixelHeight != (int)height)
            throw new InvalidDataException("Unexpected PNG dimensions.");
        var normalized = new FormatConvertedBitmap(decoder.Frames[0], System.Windows.Media.PixelFormats.Pbgra32, null, 0);
        // Force a complete pixel decode and detach from source metadata/stream.
        int stride = checked((int)width * 4);
        byte[] pixels = new byte[checked(stride * (int)height)];
        normalized.CopyPixels(pixels, stride, 0);
        var result = BitmapSource.Create((int)width, (int)height, 96, 96,
            System.Windows.Media.PixelFormats.Pbgra32, null, pixels, stride);
        result.Freeze();
        return result;
    }

    private static uint ComputeCrc(ReadOnlySpan<byte> data)
    {
        uint crc = uint.MaxValue;
        foreach (byte value in data)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xedb88320u : 0u);
        }
        return ~crc;
    }
}
