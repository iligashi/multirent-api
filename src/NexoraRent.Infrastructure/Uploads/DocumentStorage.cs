using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Options;
using NexoraRent.Core.Drivers;

namespace NexoraRent.Infrastructure.Uploads;

/// <summary>
/// Where document scans go (ADR 15): a private bucket on the image storage's service when
/// <see cref="ImageStorageOptions.UseObjectStorage"/> is on, otherwise a local folder that
/// nothing serves.
/// </summary>
public sealed class DocumentStorageOptions
{
    /// <summary>DOCUMENT_STORAGE_BUCKET: private, never the public image bucket.</summary>
    public string? Bucket { get; set; }

    /// <summary>DOCUMENT_STORAGE_DIR: the local folder (development and tests).</summary>
    public string LocalDirectory { get; set; } = "private-documents";

    /// <summary>The problems with these settings next to the image storage's.</summary>
    public IReadOnlyList<string> Problems(ImageStorageOptions images)
    {
        ArgumentNullException.ThrowIfNull(images);
        if (!images.UseObjectStorage)
        {
            return [];
        }

        if (string.IsNullOrWhiteSpace(Bucket))
        {
            return ["DOCUMENT_STORAGE_BUCKET is required for object storage"];
        }

        return string.Equals(Bucket, images.Bucket, StringComparison.OrdinalIgnoreCase)
            ? ["DOCUMENT_STORAGE_BUCKET must not be the public image bucket"]
            : [];
    }
}

/// <summary>Scans in a local folder, one file per object key; for development and tests.</summary>
public sealed class LocalDocumentStorage(IOptions<DocumentStorageOptions> options) : IDocumentStorage
{
    public async Task PutAsync(string objectKey, byte[] webp, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(webp);
        var path = PathOf(objectKey);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true);
        await file.WriteAsync(webp, cancellationToken);
    }

    public async Task<byte[]?> GetAsync(string objectKey, CancellationToken cancellationToken)
    {
        var path = PathOf(objectKey);
        return File.Exists(path) ? await File.ReadAllBytesAsync(path, cancellationToken) : null;
    }

    public Task DeleteAsync(string objectKey, CancellationToken cancellationToken)
    {
        // File.Delete throws when the folder is missing; an object already gone is not an error.
        var path = PathOf(objectKey);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        return Task.CompletedTask;
    }

    /// <summary>The file of a key, refusing any key that would leave the folder.</summary>
    private string PathOf(string objectKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(objectKey);
        var root = Path.GetFullPath(options.Value.LocalDirectory);
        var path = Path.GetFullPath(Path.Combine(root, objectKey));
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new ArgumentException("The object key leaves the document folder.", nameof(objectKey));
        }

        return path;
    }
}

/// <summary>Scans in the private bucket. Nothing here makes an object public or hands out a link to it.</summary>
public sealed class ObjectDocumentStorage(IAmazonS3 s3, IOptions<DocumentStorageOptions> options) : IDocumentStorage
{
    public async Task PutAsync(string objectKey, byte[] webp, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(webp);
        using var body = new MemoryStream(webp, writable: false);
        var request = new PutObjectRequest
        {
            BucketName = options.Value.Bucket,
            Key = objectKey,
            InputStream = body,
            ContentType = "image/webp",
        };
        request.Headers.CacheControl = "private, no-store";
        await s3.PutObjectAsync(request, cancellationToken);
    }

    public async Task<byte[]?> GetAsync(string objectKey, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await s3.GetObjectAsync(options.Value.Bucket, objectKey, cancellationToken);
            using var buffer = new MemoryStream();
            await response.ResponseStream.CopyToAsync(buffer, cancellationToken);
            return buffer.ToArray();
        }
        catch (AmazonS3Exception exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task DeleteAsync(string objectKey, CancellationToken cancellationToken) =>
        await s3.DeleteObjectAsync(new DeleteObjectRequest { BucketName = options.Value.Bucket, Key = objectKey }, cancellationToken);
}
