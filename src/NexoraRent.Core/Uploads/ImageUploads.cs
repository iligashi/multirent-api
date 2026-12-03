namespace NexoraRent.Core.Uploads;

/// <summary>An optimized image that has been stored, and the URL the site shows it at.</summary>
public sealed record StoredImage(string FileName, string Url);

/// <summary>The outcome of optimizing an upload: the WebP bytes, or why the file was refused.</summary>
public sealed record OptimizedImage(byte[]? Webp, string? Error)
{
    public static OptimizedImage Refused(string error) => new(null, error);
}

/// <summary>The limits and messages of Express's <c>middleware/upload.js</c>.</summary>
public static class ImageUploadRules
{
    /// <summary>multer's <c>fileSize</c>: 3 MB per file.</summary>
    public const int MaxFileBytes = 3 * 1024 * 1024;

    /// <summary>multer's <c>files</c>: at most 3 files in one request.</summary>
    public const int MaxFiles = 3;

    /// <summary>multer's <c>fields</c> and <c>fieldSize</c>: text fields are read but not used.</summary>
    public const int MaxFields = 10;

    public const int MaxFieldBytes = 32 * 1024;

    /// <summary>multer's <c>parts</c>: files and fields together.</summary>
    public const int MaxParts = 13;

    /// <summary>sharp's <c>limitInputPixels</c>.</summary>
    public const long MaxInputPixels = 40_000_000;

    /// <summary>Images are scaled down to fit inside this square, never up.</summary>
    public const int MaxDimension = 1600;

    public const int WebpQuality = 80;

    /// <summary>Requests processed at once, as <c>limitUploadConcurrency</c>; more get a 503.</summary>
    public const int MaxConcurrentRequests = 2;

    public const string FormatMessage = "Only JPEG, PNG, WebP, and AVIF images are allowed";
    public const string InvalidImageMessage = "Uploaded file is not a valid supported image";
    public const string BusyMessage = "Image processing capacity is currently full; try again shortly";

    public static readonly IReadOnlySet<string> MimeTypes =
        new HashSet<string>(StringComparer.Ordinal) { "image/jpeg", "image/png", "image/webp", "image/avif" };
}

/// <summary>How an upload is re-encoded: the largest side, the WebP quality, and the most pixels a file may decode to.</summary>
public sealed record ImageLimits(int MaxDimension, int WebpQuality, long MaxInputPixels)
{
    /// <summary>Car and blog images, shown on the storefront.</summary>
    public static ImageLimits Public { get; } = new(ImageUploadRules.MaxDimension, ImageUploadRules.WebpQuality, ImageUploadRules.MaxInputPixels);
}

/// <summary>Decodes an upload, checks it is one of the allowed formats and re-encodes it as WebP.</summary>
public interface IImageOptimizer
{
    OptimizedImage Optimize(byte[] file, ImageLimits limits);

    /// <summary>With the limits of storefront images.</summary>
    OptimizedImage Optimize(byte[] file) => Optimize(file, ImageLimits.Public);
}

/// <summary>Where optimized images are kept: a local folder in development, object storage in production.</summary>
public interface IImageStorage
{
    Task<StoredImage> SaveAsync(byte[] webp, CancellationToken cancellationToken);

    /// <summary>Removes a stored image by file name, such as when saving its database row failed.</summary>
    Task RemoveAsync(string fileName, CancellationToken cancellationToken);
}
