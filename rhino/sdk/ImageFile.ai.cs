using System;
using System.IO;
using System.Linq;

namespace Rhino.AI;

internal static class ImageFile
{

    private const int HeaderLength = 12;

    /// <summary>True only when both the extension and the file's own first bytes are a picture's.</summary>
    public static bool IsImage(string path)
    {
        try
        {
            if (!Path.IsPathRooted(path) || !File.Exists(path)) return false;

            return Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp"
                && IsPictureHeader(ReadHeader(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsPictureHeader(byte[] header)
    {
        bool isPng = HasAt(header, 0, 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A);
        bool isJpeg = HasAt(header, 0, 0xFF, 0xD8, 0xFF);
        bool isGif = HasAt(header, 0, 0x47, 0x49, 0x46, 0x38);
        bool isWebp = HasAt(header, 0, 0x52, 0x49, 0x46, 0x46) && HasAt(header, 8, 0x57, 0x45, 0x42, 0x50);
        return isPng || isJpeg || isGif || isWebp;
    }

    private static byte[] ReadHeader(string path)
    {
        using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] header = new byte[HeaderLength];
        int filled = 0;
        int read;
        while (filled < header.Length && (read = file.Read(header, filled, header.Length - filled)) > 0)
            filled += read;

        return [.. header.Take(filled)];
    }

    private static bool HasAt(byte[] header, int offset, params byte[] expected)
        => header.Skip(offset).Take(expected.Length).SequenceEqual(expected);

}
