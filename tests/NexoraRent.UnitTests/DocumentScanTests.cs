using System.Text.Json;
using Microsoft.Extensions.Options;
using NetVips;
using NexoraRent.Core.Drivers;
using NexoraRent.Core.Settings;
using NexoraRent.Infrastructure.Uploads;

namespace NexoraRent.UnitTests;

/// <summary>Document scans (ADR 15): the company setting, private storage and the scan image limits.</summary>
public class DocumentScanTests
{
    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("\"true\"", false)]
    [InlineData("1", false)]
    [InlineData(null, false)]
    public void Only_a_stored_json_true_turns_scans_on(string? stored, bool enabled) =>
        Assert.Equal(enabled, DocumentScanRules.IsEnabled(stored));

    [Theory]
    [InlineData("""{"document_scans_enabled":true}""", null)]
    [InlineData("""{"document_scans_enabled":false}""", null)]
    [InlineData("""{"document_scans_enabled":"true"}""", "document_scans_enabled must be true or false")]
    [InlineData("""{"document_scans_enabled":1}""", "document_scans_enabled must be true or false")]
    public void The_setting_must_be_a_boolean(string body, string? error) =>
        Assert.Equal(error, SettingsRequest.Read(JsonDocument.Parse(body).RootElement).Error);

    [Fact]
    public void Object_keys_hold_ids_only() =>
        Assert.Equal("tenants/t-1/scans/s-1", DocumentScanRules.ObjectKey("t-1", "s-1"));

    [Fact]
    public void Object_storage_needs_a_private_bucket_of_its_own()
    {
        var images = new ImageStorageOptions { UseObjectStorage = true, Bucket = "media" };

        Assert.Equal(["DOCUMENT_STORAGE_BUCKET is required for object storage"], new DocumentStorageOptions().Problems(images));
        Assert.Equal(["DOCUMENT_STORAGE_BUCKET must not be the public image bucket"], new DocumentStorageOptions { Bucket = "MEDIA" }.Problems(images));
        Assert.Empty(new DocumentStorageOptions { Bucket = "documents" }.Problems(images));
        Assert.Empty(new DocumentStorageOptions().Problems(new ImageStorageOptions { UseObjectStorage = false }));
    }

    [Fact]
    public async Task Local_storage_keeps_files_inside_its_folder()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"nexorarent-doc-tests-{Guid.NewGuid():N}");
        var storage = new LocalDocumentStorage(Options.Create(new DocumentStorageOptions { LocalDirectory = folder }));
        try
        {
            await storage.PutAsync("tenants/t/scans/s", [1, 2, 3], CancellationToken.None);
            Assert.Equal([1, 2, 3], await storage.GetAsync("tenants/t/scans/s", CancellationToken.None));

            await storage.DeleteAsync("tenants/t/scans/s", CancellationToken.None);
            await storage.DeleteAsync("tenants/t/scans/s", CancellationToken.None); // already gone: no error
            await storage.DeleteAsync("tenants/none/scans/x", CancellationToken.None); // no folder either
            Assert.Null(await storage.GetAsync("tenants/t/scans/s", CancellationToken.None));

            await Assert.ThrowsAsync<ArgumentException>(() => storage.GetAsync("../outside", CancellationToken.None));
            await Assert.ThrowsAsync<ArgumentException>(() => storage.PutAsync(Path.Combine(folder, "..", "x"), [1], CancellationToken.None));
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    [Fact]
    public void Scans_keep_more_detail_than_storefront_images()
    {
        using var source = Image.Black(3000, 1500).Linear([1], [90]).Cast(Enums.BandFormat.Uchar);
        var png = source.PngsaveBuffer();
        var optimizer = new VipsImageOptimizer();

        using var scan = Image.NewFromBuffer(optimizer.Optimize(png, DocumentScanRules.Image).Webp!);
        using var storefront = Image.NewFromBuffer(optimizer.Optimize(png).Webp!);

        Assert.Equal((2400, 1200), (scan.Width, scan.Height));
        Assert.Equal((1600, 800), (storefront.Width, storefront.Height));
    }
}
