using Microsoft.Extensions.Options;
using NexoraRent.Infrastructure.Uploads;

namespace NexoraRent.UnitTests;

public class ImageStorageTests
{
    [Fact]
    public void Object_storage_needs_a_bucket_region_and_https_public_url()
    {
        Assert.Empty(new ImageStorageOptions().Problems()); // local storage needs nothing

        Assert.Equal(
            ["OBJECT_STORAGE_BUCKET is required for object storage", "OBJECT_STORAGE_REGION is required for object storage", "OBJECT_STORAGE_PUBLIC_URL is required for object storage"],
            new ImageStorageOptions { UseObjectStorage = true }.Problems());

        Assert.Equal(
            ["OBJECT_STORAGE_PUBLIC_URL must use HTTPS", "OBJECT_STORAGE_ENDPOINT must use HTTPS"],
            new ImageStorageOptions
            {
                UseObjectStorage = true, Bucket = "b", Region = "auto",
                PublicUrl = "http://cdn.example.com", Endpoint = "http://s3.example.com",
            }.Problems());

        Assert.Empty(new ImageStorageOptions { UseObjectStorage = true, Bucket = "b", Region = "auto", PublicUrl = "https://cdn.example.com/" }.Problems());
    }

    [Fact]
    public async Task Local_storage_writes_a_new_webp_and_removes_only_inside_its_folder()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"nexorarent-storage-{Guid.NewGuid():N}");
        var storage = new LocalImageStorage(Options.Create(new ImageStorageOptions { LocalDirectory = directory }));
        try
        {
            var image = await storage.SaveAsync([1, 2, 3], TestContext.Current.CancellationToken);

            Assert.Matches(@"^[0-9a-f-]{36}\.webp$", image.FileName);
            Assert.Equal($"/uploads/{image.FileName}", image.Url);
            Assert.Equal([1, 2, 3], await File.ReadAllBytesAsync(Path.Combine(directory, image.FileName), TestContext.Current.CancellationToken));

            // A path in the name is cut to the file name, as path.basename does in Express.
            await storage.RemoveAsync($"../../{image.FileName}", TestContext.Current.CancellationToken);
            Assert.False(File.Exists(Path.Combine(directory, image.FileName)));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
