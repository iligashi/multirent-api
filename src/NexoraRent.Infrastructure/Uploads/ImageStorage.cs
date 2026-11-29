using Amazon;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Options;
using NexoraRent.Core.Uploads;

namespace NexoraRent.Infrastructure.Uploads;

/// <summary>
/// Where uploads go, as in Express's <c>config.js</c>: object storage (S3 or an S3-compatible
/// service) in production, a local folder served at <c>/uploads</c> otherwise.
/// </summary>
public sealed class ImageStorageOptions
{
    /// <summary>True in production (or with IMAGE_STORAGE=object): images go to object storage and the settings below are required.</summary>
    public bool UseObjectStorage { get; set; }

    public string? Bucket { get; set; }
    public string? Region { get; set; }

    /// <summary>An S3-compatible endpoint (R2, MinIO, ...); unset for AWS itself.</summary>
    public string? Endpoint { get; set; }

    /// <summary>The public base URL of the bucket; an image's URL is <c>{PublicUrl}/uploads/{file}</c>.</summary>
    public string? PublicUrl { get; set; }

    public bool ForcePathStyle { get; set; }

    /// <summary>The folder for local uploads (development and tests).</summary>
    public string LocalDirectory { get; set; } = "uploads";

    /// <summary>The problems with the object storage settings, as Express's production checks list them.</summary>
    public IReadOnlyList<string> Problems()
    {
        if (!UseObjectStorage)
        {
            return [];
        }

        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(Bucket)) problems.Add("OBJECT_STORAGE_BUCKET is required for object storage");
        if (string.IsNullOrWhiteSpace(Region)) problems.Add("OBJECT_STORAGE_REGION is required for object storage");
        if (string.IsNullOrWhiteSpace(PublicUrl)) problems.Add("OBJECT_STORAGE_PUBLIC_URL is required for object storage");
        else if (!IsHttpsUrl(PublicUrl)) problems.Add("OBJECT_STORAGE_PUBLIC_URL must use HTTPS");
        if (!string.IsNullOrWhiteSpace(Endpoint) && !IsHttpsUrl(Endpoint)) problems.Add("OBJECT_STORAGE_ENDPOINT must use HTTPS");
        return problems;
    }

    private static bool IsHttpsUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;
}

/// <summary>Writes uploads to <see cref="ImageStorageOptions.LocalDirectory"/>, as Express does outside production.</summary>
public sealed class LocalImageStorage(IOptions<ImageStorageOptions> options) : IImageStorage
{
    private string Directory => Path.GetFullPath(options.Value.LocalDirectory);

    public async Task<StoredImage> SaveAsync(byte[] webp, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(webp);
        System.IO.Directory.CreateDirectory(Directory);
        var fileName = $"{Guid.NewGuid()}.webp";

        // CreateNew, like `flag: 'wx'`: never overwrite an existing file.
        await using var file = new FileStream(Path.Combine(Directory, fileName), FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true);
        await file.WriteAsync(webp, cancellationToken);
        return new StoredImage(fileName, $"/uploads/{fileName}");
    }

    public Task RemoveAsync(string fileName, CancellationToken cancellationToken)
    {
        File.Delete(Path.Combine(Directory, Path.GetFileName(fileName)));
        return Task.CompletedTask;
    }
}

/// <summary>Writes uploads to the object storage bucket under <c>uploads/</c>, as Express does in production.</summary>
public sealed class ObjectImageStorage(IAmazonS3 s3, IOptions<ImageStorageOptions> options) : IImageStorage
{
    public async Task<StoredImage> SaveAsync(byte[] webp, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(webp);
        var settings = options.Value;
        var fileName = $"{Guid.NewGuid()}.webp";
        var key = $"uploads/{fileName}";

        using var body = new MemoryStream(webp, writable: false);
        var request = new PutObjectRequest
        {
            BucketName = settings.Bucket,
            Key = key,
            InputStream = body,
            ContentType = "image/webp",
        };
        request.Headers.CacheControl = "public, max-age=31536000, immutable";
        await s3.PutObjectAsync(request, cancellationToken);

        return new StoredImage(fileName, $"{settings.PublicUrl!.TrimEnd('/')}/{key}");
    }

    public async Task RemoveAsync(string fileName, CancellationToken cancellationToken) =>
        await s3.DeleteObjectAsync(new DeleteObjectRequest
        {
            BucketName = options.Value.Bucket,
            Key = $"uploads/{Path.GetFileName(fileName)}",
        }, cancellationToken);

    /// <summary>A client for the configured region and endpoint; credentials come from the usual AWS sources (AWS_ACCESS_KEY_ID, ...).</summary>
    public static AmazonS3Client CreateClient(ImageStorageOptions settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var config = new AmazonS3Config { ForcePathStyle = settings.ForcePathStyle };
        if (string.IsNullOrWhiteSpace(settings.Endpoint))
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(settings.Region);
        }
        else
        {
            config.ServiceURL = settings.Endpoint;
            config.AuthenticationRegion = settings.Region;
        }

        return new AmazonS3Client(config);
    }
}
