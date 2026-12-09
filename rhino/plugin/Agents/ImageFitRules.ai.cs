namespace Rhino.AI;

internal enum ImageEncoding
{
    Png,
    Jpeg,
}

internal readonly record struct PixelSize(int Width, int Height);

// 2576 px is the most any Claude model reads; 5 MB stays under Claude's 10 MB base64 limit and leaves room in Gemini's 20 MB request.
internal static class ImageFitRules
{

    public const int MaxLongEdge = 2576;

    public const int MaxBytes = 5 * 1024 * 1024;

    private static string[] TypesEveryVendorTakes { get; } = ["image/png", "image/jpeg", "image/webp"];

    public static bool CanSendAsIs(string mediaType, PixelSize size, int bytes)
        => TypesEveryVendorTakes.Contains(mediaType, StringComparer.OrdinalIgnoreCase)
        && Math.Max(size.Width, size.Height) <= MaxLongEdge
        && bytes <= MaxBytes;

    public static PixelSize FitWithin(PixelSize size)
    {
        int longEdge = Math.Max(size.Width, size.Height);
        if (longEdge <= MaxLongEdge)
            return size;

        double scale = (double)MaxLongEdge / longEdge;
        return new PixelSize(Math.Max(1, (int)Math.Round(size.Width * scale)), Math.Max(1, (int)Math.Round(size.Height * scale)));
    }

    public static ImageEncoding PreferredEncoding(string mediaType)
        => string.Equals(mediaType, "image/jpeg", StringComparison.OrdinalIgnoreCase) ? ImageEncoding.Jpeg : ImageEncoding.Png;

}
