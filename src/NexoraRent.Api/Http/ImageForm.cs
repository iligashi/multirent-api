using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using NexoraRent.Core.Uploads;

namespace NexoraRent.Api.Http;

/// <summary>
/// Reads image files from a <c>multipart/form-data</c> body with the limits and errors of the
/// multer setup in Express's <c>middleware/upload.js</c>: at most 3 MB per file, 3 files, 10 text
/// fields of 32 KB and 13 parts, and only the JPEG, PNG, WebP and AVIF content types.
/// <para>
/// The body is read part by part and a file at most one byte past its limit, so a large upload is
/// never held in memory. A body that is not multipart has no files, as multer skips it.
/// </para>
/// </summary>
internal static class ImageForm
{
    private const int MaxBoundaryLength = 70;

    /// <param name="field">The file field multer expects (<c>upload.array('images', 3)</c> or <c>upload.single('image')</c>).</param>
    /// <param name="maxCount">How many files that field takes; one more is multer's "Unexpected file field".</param>
    public static async Task<(List<byte[]> Files, IResult? Error)> ReadAsync(
        HttpRequest request, string field, int maxCount, CancellationToken cancellationToken)
    {
        var (files, _, error) = await ReadAsync(request, field, maxCount, FormLimits.Images, cancellationToken);
        return (files, error);
    }

    /// <summary>As above with other limits, also returning the text fields (the last value of each name).</summary>
    public static async Task<(List<byte[]> Files, Dictionary<string, string> Fields, IResult? Error)> ReadAsync(
        HttpRequest request, string field, int maxCount, FormLimits limits, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(limits);
        var files = new List<byte[]>();
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var contentType)
            || !contentType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            return (files, values, null);
        }

        var boundary = HeaderUtilities.RemoveQuotes(contentType.Boundary).Value;
        if (string.IsNullOrEmpty(boundary) || boundary.Length > MaxBoundaryLength)
        {
            return (files, values, Error(StatusCodes.Status400BadRequest, "Multipart: Boundary not found"));
        }

        var reader = new MultipartReader(boundary, request.Body) { HeadersLengthLimit = 16 * 1024 };
        int parts = 0, fields = 0;
        try
        {
            while (await reader.ReadNextSectionAsync(cancellationToken) is { } section)
            {
                if (++parts > limits.MaxParts)
                {
                    return (files, values, Error(StatusCodes.Status400BadRequest, "Too many parts"));
                }

                // Not IsFormDisposition(): that one is true only for a form-data part without a file.
                if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition)
                    || !disposition.DispositionType.Equals("form-data", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!disposition.IsFileDisposition())
                {
                    // Text fields are allowed within multer's limits; image uploads ignore them.
                    if (++fields > limits.MaxFields)
                    {
                        return (files, values, Error(StatusCodes.Status400BadRequest, "Too many fields"));
                    }

                    if (await ReadLimitedAsync(section.Body, limits.MaxFieldBytes, cancellationToken) is not { } value)
                    {
                        return (files, values, Error(StatusCodes.Status400BadRequest, "Field value too long"));
                    }

                    if (HeaderUtilities.RemoveQuotes(disposition.Name).Value is { Length: > 0 } name)
                    {
                        values[name] = System.Text.Encoding.UTF8.GetString(value);
                    }

                    continue;
                }

                // multer checks, in this order: the file limit, the field and its count, the type, the size.
                if (files.Count >= limits.MaxFiles)
                {
                    return (files, values, Error(StatusCodes.Status413PayloadTooLarge, "Too many files"));
                }

                if (HeaderUtilities.RemoveQuotes(disposition.Name).Value != field || files.Count >= maxCount)
                {
                    return (files, values, Error(StatusCodes.Status400BadRequest, "Unexpected file field"));
                }

                if (section.ContentType is null || !ImageUploadRules.MimeTypes.Contains(section.ContentType.Trim().ToLowerInvariant()))
                {
                    return (files, values, Error(StatusCodes.Status400BadRequest, ImageUploadRules.FormatMessage));
                }

                if (await ReadLimitedAsync(section.Body, limits.MaxFileBytes, cancellationToken) is not { } file)
                {
                    return (files, values, Error(StatusCodes.Status413PayloadTooLarge, "File too large"));
                }

                files.Add(file);
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException)
        {
            return (files, values, Error(StatusCodes.Status400BadRequest, "Unexpected end of form"));
        }

        return (files, values, null);
    }

    /// <summary>The section's bytes, or null when there are more than <paramref name="limit"/>.</summary>
    private static async Task<byte[]?> ReadLimitedAsync(Stream body, int limit, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > limit)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static IResult Error(int status, string message) => ErrorHandling.Error(status, message);
}

/// <summary>The limits of one kind of multipart upload.</summary>
internal sealed record FormLimits(int MaxFileBytes, int MaxFiles, int MaxFields, int MaxFieldBytes, int MaxParts)
{
    /// <summary>multer's limits for car and blog images (<c>middleware/upload.js</c>).</summary>
    public static FormLimits Images { get; } = new(
        ImageUploadRules.MaxFileBytes, ImageUploadRules.MaxFiles, ImageUploadRules.MaxFields, ImageUploadRules.MaxFieldBytes, ImageUploadRules.MaxParts);
}
