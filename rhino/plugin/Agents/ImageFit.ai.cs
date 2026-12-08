using Eto.Drawing;

namespace Rhino.AI;

internal static class ImageFit
{

    public static Attachment? Fit(Attachment attachment) => attachment.Kind switch
    {
        AttachmentKind.TextFile => attachment,
        AttachmentKind.Image => FitImage(attachment),
        _ => throw new ArgumentOutOfRangeException(nameof(attachment), attachment.Kind, null),
    };

    private static Attachment? FitImage(Attachment attachment)
    {
        using Bitmap? source = Decode(attachment.Data);
        if (source is null)
            return null;

        PixelSize size = new(source.Width, source.Height);
        if (ImageFitRules.CanSendAsIs(attachment.MediaType, size, attachment.Data.Length))
            return attachment;

        PixelSize fitted = ImageFitRules.FitWithin(size);
        if (ImageFitRules.PreferredEncoding(attachment.MediaType) == ImageEncoding.Png)
        {
            using Bitmap transparent = Render(source, fitted, isOpaque: false);
            byte[] png = transparent.ToByteArray(ImageFormat.Png);
            if (png.Length <= ImageFitRules.MaxBytes)
                return attachment with { MediaType = "image/png", Data = png };
        }

        using Bitmap opaque = Render(source, fitted, isOpaque: true);
        return attachment with { MediaType = "image/jpeg", Data = opaque.ToByteArray(ImageFormat.Jpeg) };
    }

    private static Bitmap? Decode(byte[] data)
    {
        try
        {
            return new Bitmap(data);
        }
        catch (Exception)
        {
            // Each platform's decoder throws its own exception type for bytes it can't read.
            return null;
        }
    }

    private static Bitmap Render(Bitmap source, PixelSize size, bool isOpaque)
    {
        Bitmap target = new(size.Width, size.Height, isOpaque ? PixelFormat.Format24bppRgb : PixelFormat.Format32bppRgba);
        using Graphics graphics = new(target);
        graphics.ImageInterpolation = ImageInterpolation.High;
        graphics.Clear(isOpaque ? Colors.White : Colors.Transparent);
        graphics.DrawImage(source, 0, 0, size.Width, size.Height);
        return target;
    }

}
