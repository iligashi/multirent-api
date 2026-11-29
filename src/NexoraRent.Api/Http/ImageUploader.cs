using NexoraRent.Core.Uploads;

namespace NexoraRent.Api.Http;

/// <summary>Optimizes and stores the files of one upload request, all or none.</summary>
internal sealed class ImageUploader(IImageOptimizer optimizer, IImageStorage storage, ILogger<ImageUploader> logger)
{
    /// <summary>
    /// Every file is checked before any is stored, so a bad second file leaves nothing behind.
    /// Returns the stored images, or the 400 for the first file that is not a supported image.
    /// </summary>
    public async Task<(List<StoredImage> Images, IResult? Error)> SaveAsync(IReadOnlyList<byte[]> files, CancellationToken cancellationToken)
    {
        var optimized = new List<byte[]>(files.Count);
        foreach (var file in files)
        {
            var result = optimizer.Optimize(file);
            if (result.Webp is null)
            {
                return ([], ErrorHandling.Error(StatusCodes.Status400BadRequest, result.Error!));
            }

            optimized.Add(result.Webp);
        }

        var stored = new List<StoredImage>(optimized.Count);
        try
        {
            foreach (var webp in optimized)
            {
                stored.Add(await storage.SaveAsync(webp, cancellationToken));
            }
        }
        catch
        {
            await RemoveAsync(stored);
            throw;
        }

        return (stored, null);
    }

    /// <summary>Removes stored images whose rows were not saved; a failure is logged, not thrown.</summary>
    public async Task RemoveAsync(IEnumerable<StoredImage> images)
    {
        foreach (var image in images)
        {
            try
            {
                // Clean up even if the client went away.
                await storage.RemoveAsync(image.FileName, CancellationToken.None);
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Uploaded image cleanup failed for {FileName}", image.FileName);
            }
        }
    }
}
