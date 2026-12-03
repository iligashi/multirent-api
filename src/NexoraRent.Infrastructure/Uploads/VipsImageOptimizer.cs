using NetVips;
using NexoraRent.Core.Uploads;

namespace NexoraRent.Infrastructure.Uploads;

/// <summary>
/// Port of <c>saveOptimizedImage</c> in Express, on libvips (the engine sharp wraps): the upload is
/// rotated by its EXIF orientation, scaled down to fit 1600×1600 and saved as WebP at quality 80
/// (document scans keep more: <see cref="ImageLimits"/>).
/// <para>
/// Uploads are untrusted, so only the JPEG, PNG, WebP and HEIF loaders may run (every other
/// libvips loader is blocked), the pixel count is checked from the header before anything is
/// decoded, and all metadata (EXIF with GPS, XMP, comments) is left out of the result.
/// </para>
/// </summary>
public sealed class VipsImageOptimizer : IImageOptimizer
{
    private static readonly string[] AllowedLoaders =
        ["VipsForeignLoadJpeg", "VipsForeignLoadPng", "VipsForeignLoadWebp", "VipsForeignLoadHeif"];

    private static readonly Lazy<bool> Configured = new(() =>
    {
        // Nothing is shared between uploads, so libvips' operation cache would only hold memory.
        Cache.Max = 0;
        Cache.MaxFiles = 0;
        Cache.MaxMem = 0;

        Operation.Block("VipsForeignLoad", true);
        foreach (var loader in AllowedLoaders)
        {
            Operation.Block(loader, false);
        }

        return true;
    });

    public VipsImageOptimizer() => _ = Configured.Value;

    public OptimizedImage Optimize(byte[] file) => Optimize(file, ImageLimits.Public);

    public OptimizedImage Optimize(byte[] file, ImageLimits limits)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(limits);
        try
        {
            // Sequential access reads the header only; pixels are decoded by the thumbnail below.
            using (var header = Image.NewFromBuffer(file, access: Enums.Access.Sequential, failOn: Enums.FailOn.Error))
            {
                if (!IsAllowedFormat(header))
                {
                    return OptimizedImage.Refused(ImageUploadRules.FormatMessage);
                }

                if ((long)header.Width * header.Height > limits.MaxInputPixels)
                {
                    return OptimizedImage.Refused(ImageUploadRules.InvalidImageMessage);
                }
            }

            using var resized = Image.ThumbnailBuffer(
                file,
                limits.MaxDimension,
                height: limits.MaxDimension,
                size: Enums.Size.Down,
                outputProfile: "srgb",
                failOn: Enums.FailOn.Error);
            return new OptimizedImage(resized.WebpsaveBuffer(q: limits.WebpQuality, keep: Enums.ForeignKeep.None), null);
        }
        catch (VipsException)
        {
            // Not an image, a truncated one, or a format whose loader is blocked.
            return OptimizedImage.Refused(ImageUploadRules.InvalidImageMessage);
        }
    }

    /// <summary>JPEG, PNG and WebP, and HEIF only when it is AVIF (AV1-compressed), not HEIC.</summary>
    private static bool IsAllowedFormat(Image header)
    {
        var loader = (string)header.Get("vips-loader");
        if (loader.StartsWith("heifload", StringComparison.Ordinal))
        {
            return header.Contains("heif-compression") && (string)header.Get("heif-compression") == "av1";
        }

        return loader.StartsWith("jpegload", StringComparison.Ordinal)
            || loader.StartsWith("pngload", StringComparison.Ordinal)
            || loader.StartsWith("webpload", StringComparison.Ordinal);
    }
}
